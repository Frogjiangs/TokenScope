using System.Text.Json;
using TokenScope.Core.Configuration;
using TokenScope.Core.Harnesses;

namespace TokenScope.Core.ClaudeCode;

/// <summary>Why a transcript root is followed. One root can have several.</summary>
public sealed record ClaudeRootSource(
    string Kind,
    string? InstanceId = null,
    bool? InstanceEnabled = null,
    string? Via = null,
    string? T3Home = null);

/// <summary>
/// A Claude Code config directory whose <c>projects</c> folder is followed.
/// <see cref="IsT3InstanceDirectory"/> marks a directory a T3 Code Claude
/// provider instance uses as its own CLAUDE_CONFIG_DIR (not the shared
/// <c>~/.claude</c>), the only kind the optional instance-directory
/// attribution rule may use.
/// </summary>
public sealed record ClaudeProjectRoot(
    string Key,
    string ConfigDirectory,
    string ProjectsPath,
    IReadOnlyList<ClaudeRootSource> Sources)
{
    public bool IsDefaultHome { get; init; }

    public bool IsT3InstanceDirectory =>
        !IsDefaultHome && Sources.Any(static source => source.Kind == ClaudeRootKinds.T3Instance);
}

public static class ClaudeRootKinds
{
    public const string Default = "default";
    public const string Wsl = "wsl";
    public const string T3Instance = "t3-instance";
    public const string Setting = "setting";
    public const string Environment = "environment";
    public const string Explicit = "explicit";
}

public sealed record ClaudeT3InstanceStatus(
    string InstanceId,
    bool Enabled,
    string Via,
    string? ConfigDirectory,
    string? Issue);

public sealed record ClaudeT3HomeStatus(
    string Path,
    string Origin,
    bool Exists,
    bool SettingsRead,
    string? Issue,
    IReadOnlyList<ClaudeT3InstanceStatus> ClaudeInstances);

public sealed record ClaudeRootDiscovery(
    IReadOnlyList<ClaudeProjectRoot> Roots,
    IReadOnlyList<ClaudeT3HomeStatus> T3Homes,
    IReadOnlyList<string> Issues,
    DateTimeOffset DiscoveredAt);

public sealed record ClaudeRootDiscoveryOptions
{
    public required string UserProfile { get; init; }

    /// <summary>T3 Code home folders (each holding userdata/settings.json) with where each came from.</summary>
    public IReadOnlyList<(string Path, string Origin)> T3Homes { get; init; } = [];

    /// <summary>Claude config (or projects) folders the user listed in TokenScope settings.</summary>
    public IReadOnlyList<string> ConfiguredDirectories { get; init; } = [];

    /// <summary>The CLAUDE_CONFIG_DIR TokenScope itself inherited; it only ever adds roots.</summary>
    public string? InheritedClaudeConfigDir { get; init; }

    /// <summary>Optional verified local WSL2 home resolver; null disables WSL root discovery and WSL path admission.</summary>
    public WslLocalHomeResolver? WslResolver { get; init; }

    internal FixtureSources? Fixture { get; init; }

    public static ClaudeRootDiscoveryOptions FromEnvironment(
        IReadOnlyList<string>? configuredDirectories = null,
        WslLocalHomeResolver? wslResolver = null)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var homes = new List<(string, string)>();
        var configured = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            homes.Add((configured.Trim(), "T3CODE_HOME"));
        }

        // The locations T3 Code itself uses: its default home and the
        // per-install home its launcher sets (see T3CodeAnalyticsService).
        homes.Add((Path.Combine(profile, ".t3"), "default"));
        homes.Add((Path.Combine(local, "T3-School", "t3"), "install"));
        return new ClaudeRootDiscoveryOptions
        {
            UserProfile = profile,
            T3Homes = homes,
            ConfiguredDirectories = configuredDirectories ?? [],
            InheritedClaudeConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
            WslResolver = wslResolver
        };
    }
}

/// <summary>
/// Finds every Claude Code transcript root on this machine as a union:
/// <c>~/.claude</c> always; the config directory of every T3 Code Claude
/// provider instance, resolved the way T3 resolves it (instance
/// <c>homePath</c>, else the instance's CLAUDE_CONFIG_DIR environment
/// entry, else the default home); directories listed in TokenScope
/// settings; and an inherited CLAUDE_CONFIG_DIR, which is appended and
/// never replaces anything.
/// </summary>
public static class ClaudeProjectRootDiscovery
{
    private const string T3ClaudeDriver = "claudeAgent";

    private sealed class RootBuilder(string config, string keyHint, bool isDefault)
    {
        public string Config { get; } = config;
        public string KeyHint { get; } = keyHint;
        public bool IsDefault { get; set; } = isDefault;
        public List<ClaudeRootSource> Sources { get; } = [];
    }

    public static ClaudeRootDiscovery Discover(ClaudeRootDiscoveryOptions options)
    {
        var roots = new List<RootBuilder>();
        var issues = new List<string>();

        void Add(string configDirectory, ClaudeRootSource source, string keyHint, bool isDefault)
        {
            var existing = roots.Find(root =>
                string.Equals(root.Config, configDirectory, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new RootBuilder(configDirectory, keyHint, isDefault);
                roots.Add(existing);
            }

            existing.IsDefault |= isDefault;
            existing.Sources.Add(source);
        }

        var effectiveWslResolver = options.Fixture is null ? options.WslResolver : null;

        var defaultHome = NormalizeDirectory(Path.Combine(options.UserProfile, ".claude"), options.UserProfile, out _)!;
        Add(defaultHome, new ClaudeRootSource(ClaudeRootKinds.Default), "default", isDefault: true);

        if (effectiveWslResolver is { ReachableHomes.Count: > 0 })
        {
            foreach (var home in effectiveWslResolver.ReachableHomes)
            {
                if (!home.IsReachable || string.IsNullOrWhiteSpace(home.HomePath))
                {
                    continue;
                }

                var candidate = WslLocalHomeResolver.CombinePath(home.HomePath, ".claude");
                if (!effectiveWslResolver.TryNormalizeVerifiedLocalPath(candidate, out var configDir))
                {
                    continue;
                }

                Add(
                    configDir,
                    new ClaudeRootSource(ClaudeRootKinds.Wsl, home.DistroName, Via: "wsl"),
                    $"wsl:{home.DistroName}",
                    isDefault: false);
            }
        }

        var homeStatuses = new List<ClaudeT3HomeStatus>();
        var seenHomes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawHome, origin) in options.T3Homes)
        {
            var home = NormalizeDirectory(rawHome, options.UserProfile, out var homeIssue, effectiveWslResolver);
            if (home is null)
            {
                homeStatuses.Add(new ClaudeT3HomeStatus(rawHome, origin, false, false, homeIssue, []));
                continue;
            }

            if (!seenHomes.Add(home))
            {
                continue;
            }

            homeStatuses.Add(ReadT3Home(home, origin, options.UserProfile, defaultHome, Add, options.Fixture, effectiveWslResolver));
        }

        var settingIndex = 0;
        foreach (var configured in options.ConfiguredDirectories)
        {
            settingIndex++;
            var directory = NormalizeDirectory(
                Environment.ExpandEnvironmentVariables(configured ?? string.Empty),
                options.UserProfile,
                out var issue,
                effectiveWslResolver);
            if (directory is null)
            {
                issues.Add($"设置中的第 {settingIndex} 个 Claude 目录无法使用：{issue}");
                continue;
            }

            Add(ConfigFromEither(directory), new ClaudeRootSource(ClaudeRootKinds.Setting), $"setting:{settingIndex}", false);
        }

        if (!string.IsNullOrWhiteSpace(options.InheritedClaudeConfigDir))
        {
            var environmentIndex = 0;
            foreach (var part in options.InheritedClaudeConfigDir.Split(
                         [',', ';'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                environmentIndex++;
                var directory = NormalizeDirectory(part, options.UserProfile, out var issue, effectiveWslResolver);
                if (directory is null)
                {
                    issues.Add($"继承的 CLAUDE_CONFIG_DIR 第 {environmentIndex} 项无法使用：{issue}");
                    continue;
                }

                Add(directory, new ClaudeRootSource(ClaudeRootKinds.Environment), $"env:{environmentIndex}", false);
            }
        }

        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = roots.Select(root =>
        {
            var key = root.KeyHint;
            for (var suffix = 2; !usedKeys.Add(key); suffix++)
            {
                key = $"{root.KeyHint}#{suffix}";
            }

            return new ClaudeProjectRoot(
                key,
                root.Config,
                WslLocalHomeResolver.CombinePath(root.Config, "projects"),
                root.Sources.ToArray())
            {
                IsDefaultHome = root.IsDefault
            };
        }).ToArray();
        return new ClaudeRootDiscovery(result, homeStatuses, issues, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Fixed roots given by a caller (tests, tools). They are followed as is
    /// and are never treated as T3 instance directories.
    /// </summary>
    public static ClaudeRootDiscovery Explicit(IReadOnlyList<string> projectRoots) =>
        new(
            projectRoots
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((projects, index) => new ClaudeProjectRoot(
                    $"explicit:{index + 1}",
                    Path.GetDirectoryName(projects) ?? projects,
                    projects,
                    [new ClaudeRootSource(ClaudeRootKinds.Explicit)]))
                .ToArray(),
            [],
            [],
            DateTimeOffset.UtcNow);

    private static ClaudeT3HomeStatus ReadT3Home(
        string home,
        string origin,
        string userProfile,
        string defaultHome,
        Action<string, ClaudeRootSource, string, bool> add,
        FixtureSources? fixture,
        WslLocalHomeResolver? wslResolver = null)
    {
        if (fixture is not null && !fixture.AllowsSourcePath(home))
            return new ClaudeT3HomeStatus(home, origin, false, false, "Fixture T3 home is not readable.", []);
        if (!Directory.Exists(home))
        {
            return new ClaudeT3HomeStatus(home, origin, false, false, null, []);
        }

        var settingsPath = WslLocalHomeResolver.CombinePath(home, "userdata", "settings.json");
        if (fixture is not null && !fixture.AllowsSourcePath(settingsPath))
            return new ClaudeT3HomeStatus(home, origin, true, false, "Fixture T3 settings path is not readable.", []);
        if (!File.Exists(settingsPath))
        {
            return new ClaudeT3HomeStatus(home, origin, true, false, "没有 userdata\\settings.json", []);
        }

        JsonDocument document;
        try
        {
            using var stream = new FileStream(
                fixture?.RequireSourcePath(settingsPath) ?? settingsPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            document = JsonDocument.Parse(stream);
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException)
        {
            return new ClaudeT3HomeStatus(home, origin, true, false, $"T3 设置无法读取（{exception.GetType().Name}）", []);
        }

        using (document)
        {
            var instances = new List<ClaudeT3InstanceStatus>();
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("providerInstances", out var providerInstances)
                || providerInstances.ValueKind != JsonValueKind.Object)
            {
                return new ClaudeT3HomeStatus(home, origin, true, true, null, instances);
            }

            foreach (var instance in providerInstances.EnumerateObject())
            {
                if (instance.Value.ValueKind != JsonValueKind.Object
                    || !string.Equals(String(instance.Value, "driver"), T3ClaudeDriver, StringComparison.Ordinal))
                {
                    continue;
                }

                var enabled = !instance.Value.TryGetProperty("enabled", out var flag)
                              || flag.ValueKind != JsonValueKind.False;
                var (configDirectory, via, issue) = fixture is null
                    ? ResolveInstanceConfigDirectory(instance.Value, userProfile, wslResolver)
                    : fixture.ResolveProviderHome(instance.Value, T3ClaudeDriver);
                if (configDirectory is null)
                {
                    instances.Add(new ClaudeT3InstanceStatus(instance.Name, enabled, via, null, issue));
                    continue;
                }

                var isDefault = string.Equals(configDirectory, defaultHome, StringComparison.OrdinalIgnoreCase);
                add(
                    configDirectory,
                    new ClaudeRootSource(ClaudeRootKinds.T3Instance, instance.Name, enabled, via, home),
                    $"t3:{instance.Name}",
                    isDefault);
                instances.Add(new ClaudeT3InstanceStatus(instance.Name, enabled, via, configDirectory, issue));
            }

            return new ClaudeT3HomeStatus(home, origin, true, true, null, instances);
        }
    }

    /// <summary>
    /// The same order T3 Code uses: a non-empty <c>config.homePath</c>
    /// (with <c>~</c> expanded), else the last CLAUDE_CONFIG_DIR entry of the
    /// instance's environment, else the default home. T3 can also inherit
    /// CLAUDE_CONFIG_DIR from its own process, which TokenScope cannot see;
    /// <c>~/.claude</c> is followed in any case.
    /// </summary>
    private static (string? ConfigDirectory, string Via, string? Issue) ResolveInstanceConfigDirectory(
        JsonElement instance,
        string userProfile,
        WslLocalHomeResolver? wslResolver = null)
    {
        var config = instance.TryGetProperty("config", out var rawConfig) && rawConfig.ValueKind == JsonValueKind.Object
            ? rawConfig
            : default;
        var homePath = config.ValueKind == JsonValueKind.Object ? String(config, "homePath")?.Trim() : null;
        if (!string.IsNullOrEmpty(homePath))
        {
            var resolved = NormalizeDirectory(homePath, userProfile, out var issue, wslResolver);
            return (resolved, "homePath", issue);
        }

        if (instance.TryGetProperty("environment", out var environment)
            && environment.ValueKind == JsonValueKind.Array)
        {
            JsonElement? last = null;
            foreach (var entry in environment.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && string.Equals(String(entry, "name"), "CLAUDE_CONFIG_DIR", StringComparison.Ordinal))
                {
                    last = entry;
                }
            }

            if (last is { } variable)
            {
                if (variable.TryGetProperty("valueRedacted", out var redacted) && redacted.ValueKind == JsonValueKind.True)
                {
                    return (null, "instance-environment", "T3 把该实例的 CLAUDE_CONFIG_DIR 作为敏感值另存，无法读取");
                }

                var value = String(variable, "value")?.Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    var resolved = NormalizeDirectory(value, userProfile, out var issue, wslResolver);
                    return (resolved, "instance-environment", issue);
                }
            }
        }

        return (NormalizeDirectory(Path.Combine(userProfile, ".claude"), userProfile, out _), "default-home", null);
    }

    /// <summary>
    /// A listed folder may be a config directory or its projects folder.
    /// </summary>
    private static string ConfigFromEither(string directory)
    {
        if (directory.StartsWith("\\\\", StringComparison.Ordinal))
        {
            var lastSeparator = directory.LastIndexOf('\\');
            if (lastSeparator > 2
                && string.Equals(directory[(lastSeparator + 1)..], "projects", StringComparison.OrdinalIgnoreCase))
            {
                return directory[..lastSeparator];
            }

            return directory;
        }

        return string.Equals(Path.GetFileName(directory), "projects", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(directory) ?? directory
            : directory;
    }

    internal static string? NormalizeDirectory(
        string? value,
        string userProfile,
        out string? issue,
        WslLocalHomeResolver? wslResolver = null)
    {
        issue = null;
        var text = value?.Trim().Trim('"');
        if (string.IsNullOrEmpty(text))
        {
            issue = "路径为空";
            return null;
        }

        if (text == "~")
        {
            text = userProfile;
        }
        else if (text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            text = Path.Combine(userProfile, text[2..]);
        }

        try
        {
            if (wslResolver is not null && wslResolver.TryNormalizeVerifiedLocalPath(text, out var wslPath))
            {
                return wslPath.TrimEnd('\\');
            }

            if (text.StartsWith("\\\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
            {
                issue = "网络路径不采集";
                return null;
            }

            if (!Path.IsPathFullyQualified(text))
            {
                issue = "相对路径无法确定位置";
                return null;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or NotSupportedException
                                              or PathTooLongException)
        {
            issue = "路径格式无效";
            return null;
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
