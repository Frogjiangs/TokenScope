using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.Configuration;
using TokenScope.Core.IO;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeQuotaSignalOptions
{
    /// <summary>T3 Code homes (each holding <c>userdata\settings.json</c> and <c>userdata\logs\provider</c>).</summary>
    public IReadOnlyList<string> T3Homes { get; init; } = [];

    /// <summary>The default Claude Code config directory (<c>~/.claude</c>).</summary>
    public string? DefaultConfigDirectory { get; init; }

    /// <summary>Where the default directory keeps <c>.claude.json</c> (<c>~/.claude.json</c>).</summary>
    public string? DefaultClaudeJsonPath { get; init; }

    /// <summary>Further config directories (an inherited CLAUDE_CONFIG_DIR, appended, never replacing).</summary>
    public IReadOnlyList<string> ExtraConfigDirectories { get; init; } = [];

    /// <summary>Claude Desktop data root (<c>%LOCALAPPDATA%\Claude-Data</c>).</summary>
    public string? DesktopDataRoot { get; init; }

    /// <summary>Folder of one-time seed CSV exports of T3 rate_limit_events.</summary>
    public string? SeedDirectory { get; init; }

    internal FixtureSources? Fixture { get; init; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);

    public long LogByteBudgetPerPass { get; init; } = 256L * 1024 * 1024;

    /// <summary>Between full log listings, check only recently written or unfinished provider log files.</summary>
    public bool ColdFileTiering { get; init; }

    /// <summary>Monotonic millisecond clock for the log full-round interval; injectable for specs.</summary>
    internal Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;

    /// <summary>The machine's own locations, as T3 Code and Claude Code use them.</summary>
    public static ClaudeQuotaSignalOptions ForCurrentUser(string? seedDirectory)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var homes = new List<string>();
        var configured = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            homes.Add(configured.Trim());
        }

        homes.Add(Path.Combine(profile, ".t3"));
        homes.Add(Path.Combine(local, "T3-School", "t3"));
        var inherited = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return new ClaudeQuotaSignalOptions
        {
            T3Homes = homes,
            DefaultConfigDirectory = Path.Combine(profile, ".claude"),
            DefaultClaudeJsonPath = Path.Combine(profile, ".claude.json"),
            ExtraConfigDirectories = string.IsNullOrWhiteSpace(inherited)
                ? []
                : inherited.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            DesktopDataRoot = Path.Combine(local, "Claude-Data"),
            SeedDirectory = seedDirectory,
            ColdFileTiering = true
        };
    }
}

/// <summary>A Claude Code config directory and what it is signed in to (hashes and plan enums only).</summary>
public sealed record ClaudeQuotaConfigLocation(
    string Label,
    IReadOnlyList<string> Instances,
    bool Exists,
    string? AccountHash,
    string? OrgHash,
    string? PlanType,
    string? RateLimitTier,
    string? CachedUsageAccountHash,
    DateTimeOffset? CachedUsageFetchedAt,
    int AccountsSeenInBackups,
    string? Issue);

public sealed record ClaudeQuotaLogStatus(
    string T3Home,
    bool Exists,
    int Files,
    long BytesRead,
    int EventsParsed,
    bool CaughtUp);

public sealed record ClaudeQuotaSeedStatus(
    string File,
    int RowsParsed,
    int NewObservations,
    DateTimeOffset ImportedAt);

public sealed record ClaudeQuotaSignalStatus(
    string State,
    DateTimeOffset? LastPassAt,
    DateTimeOffset? LastNewDataAt,
    string? LastError,
    IReadOnlyList<ClaudeQuotaConfigLocation> Configs,
    IReadOnlyList<ClaudeQuotaLogStatus> Logs,
    IReadOnlyList<ClaudeQuotaSeedStatus> Seeds,
    IReadOnlyDictionary<string, long> NewObservationsBySource,
    IReadOnlyList<string> Issues);

/// <summary>
/// Keeps every Claude quota reading this machine produces before its source
/// rotates away: T3 provider logs (rate_limit_event, about ten days of
/// rotation), the cached usage in each config directory's <c>.claude.json</c>,
/// the Desktop plan-usage history and the transcript limit notices. Every
/// write is an <c>INSERT OR IGNORE</c> under a path-independent key, so any
/// replay, restart or overlap adds nothing twice and changes nothing stored.
/// </summary>
public sealed class ClaudeQuotaSignalCollector
{
    private const string CursorMetaPrefix = "quota_signals.t3_log_cursors:";
    private const int LogChunkBytes = 64 * 1024;
    private const int MaximumEventLineBytes = 64 * 1024;
    // The end of a turn carries the whole answer beside its counters.
    private const int MaximumResultLineBytes = 1024 * 1024;
    private const int HeadBytes = 256;
    private readonly ClaudeQuotaIdentities _identities = new();
    private readonly Dictionary<string, (DateTimeOffset At, DateTime WriteTime, string? Account)> _desktopContexts = [];
    private readonly HashSet<string> _ambiguousOrganizations = [];
    private readonly HashSet<string> _scannedHomes = [];
    private static readonly TimeSpan SlowSourceInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LogFullRoundInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LogHotFileWindow = TimeSpan.FromMinutes(10);
    private readonly ClaudeQuotaSignalStore _store;
    private readonly ClaudeQuotaSignalOptions _options;
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly Dictionary<string, LogDirectoryState> _logDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, DateTime Write, ClaudeConfigSnapshot Snapshot)> _configFiles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, DateTime WriteUtc)> _seedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ClaudeQuotaSeedStatus> _seedStatus = [];
    private readonly Dictionary<string, long> _newBySource = new(StringComparer.Ordinal);
    private sealed record InstanceLogin(string T3Root, string ClaudeJsonPath, ClaudeQuotaSignalStore.NativeLogin Login,
        ClaudeQuotaSignalStore.NativePlan? Profile)
    {
        public bool Matches(string? account, string? organization, string? plan, string? tier) =>
            Login.AccountKey == account && Login.OrgKey == organization && Profile?.Plan == plan && Profile?.Tier == tier;
    }
    private sealed record LoginScan(ClaudeQuotaSignalStore.NativeBindings Bindings, IReadOnlyList<InstanceLogin> Instances);
    private volatile LoginScan? _loginScan;
    private IReadOnlyList<ClaudeQuotaConfigLocation> _configs = [];
    private IReadOnlyList<ClaudeQuotaLogStatus> _logs = [];
    private IReadOnlyList<string> _issues = [];
    private DateTimeOffset? _lastPassAt;
    private DateTimeOffset? _lastNewDataAt;
    private DateTimeOffset _lastSlowPassAt = DateTimeOffset.MinValue;
    private string? _lastError;
    private string _state = "not_started";
    private bool _initialized;

    public ClaudeQuotaSignalCollector(ClaudeQuotaSignalStore store, ClaudeQuotaSignalOptions options)
    {
        _store = store;
        _options = options;
    }

    public event EventHandler? DataChanged;

    public ClaudeQuotaSignalStore Store => _store;
    internal Task StartupReadAhead { get; set; } = Task.CompletedTask;

    // Called only for an account with no live binding. The pool can be visible
    // just before the scan that produced it. Keep history until the two agree.
    internal bool LoginPending(ClaudeQuotaSignalStore.NativeBindings bindings, string account,
        string? organization, string? plan, string? tier)
    {
        var scan = _loginScan;
        return scan is null || !ReferenceEquals(scan.Bindings, bindings)
            || scan.Instances.Any(x => x.Matches(account, organization, plan, tier));
    }

    public ClaudeQuotaSignalStatus GetStatus()
    {
        lock (_newBySource)
        {
            return new ClaudeQuotaSignalStatus(
                Volatile.Read(ref _state),
                _lastPassAt,
                _lastNewDataAt,
                Volatile.Read(ref _lastError),
                _configs,
                _logs,
                _seedStatus.ToArray(),
                new Dictionary<string, long>(_newBySource, StringComparer.Ordinal),
                _issues);
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _state, "catching_up");
        while (!cancellationToken.IsCancellationRequested)
        {
            var delay = _options.PollInterval;
            try
            {
                var caughtUp = await RunOnceAsync(cancellationToken);
                // A byte budget is a yield point, not an idle poll. Allow other
                // collectors to run, then finish pending complete records. On
                // no progress, a partial line or an error keep the normal pace.
                if (!caughtUp && _logs.Any(log => !log.CaughtUp && log.BytesRead > 0)
                    && delay > TimeSpan.FromSeconds(1))
                    delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _lastError, exception.GetType().Name);
                Volatile.Write(ref _state, "degraded");
            }

            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        Volatile.Write(ref _state, "stopped");
    }

    /// <summary>
    /// One pass over every source. Config directories provide timestamped
    /// evidence, not a present-day stamp for historical events. The provider
    /// logs come next; the seed export, Desktop history and transcript notices
    /// follow once the logs are caught up, so the richer log rows and their
    /// rejected events are stored before anything that refers to them.
    /// </summary>
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await _passGate.WaitAsync(cancellationToken);
        try
        {
            if (!_initialized)
            {
                await _store.InitializeAsync(cancellationToken);
                _initialized = true;
            }

            var now = DateTimeOffset.UtcNow;
            var issues = new List<string>();
            long added = 0;
            var homes = DiscoverT3Homes(issues);
            var configs = DiscoverConfigs(homes, issues);
            var links = new List<ClaudeQuotaLink>();
            var ambiguousInstances = configs.SelectMany(config => config.Instances)
                .GroupBy(name => name).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            added += await CollectConfigSnapshotsAsync(configs, links, now, cancellationToken);

            var logStatus = new List<ClaudeQuotaLogStatus>();
            var caughtUp = true;
            foreach (var home in homes)
            {
                var (status, count) = await CollectLogsAsync(home, now, cancellationToken);
                logStatus.Add(status);
                caughtUp &= status.CaughtUp;
                added += count;
            }

            if (caughtUp && (now - _lastSlowPassAt >= SlowSourceInterval || _lastSlowPassAt == DateTimeOffset.MinValue))
            {
                added += await CollectSeedsAsync(now, issues, cancellationToken);
                added += await CollectDesktopAsync(links, now, issues, cancellationToken);
                added += await CollectLimitEventsAsync(now, cancellationToken);
                _lastSlowPassAt = now;
            }

            var activeProfiles = new Dictionary<ClaudeQuotaSignalStore.NativeLogin, ClaudeQuotaSignalStore.NativePlan>();
            foreach (var config in configs)
                if (config.Current is { OauthAccountHash: { } account, OauthOrgHash: { } org } current)
                {
                    var profile = new ClaudeQuotaSignalStore.NativePlan(current.PlanType, current.RateLimitTier, config.CurrentObservationKey);
                    foreach (var instance in config.Instances)
                        activeProfiles[new(instance, account, org)] = profile;
                }
            await StartupReadAhead.WaitAsync(cancellationToken);
            var conflicts = await _store.ResolveAsync(_identities, links, ambiguousInstances, _ambiguousOrganizations,
                DateTimeOffset.UtcNow, cancellationToken, activeProfiles);
            RememberLogins(homes, configs, ambiguousInstances);
            _configs = configs.Select(config =>
            {
                var location = config.Location;
                return location.AccountHash is { } key && _identities.Issue(ClaudeIdentityKind.Account, key) is { } issue
                    ? location with { AccountHash = null, OrgHash = null, CachedUsageAccountHash = null, Issue = issue }
                    : location;
            }).ToArray();
            _logs = logStatus;
            _issues = issues;
            _lastPassAt = now;
            Volatile.Write(ref _lastError, null);
            Volatile.Write(ref _state, caughtUp ? "watching" : "catching_up");
            if (added > 0 || conflicts)
            {
                _lastNewDataAt = now;
                DataChanged?.Invoke(this, EventArgs.Empty);
            }

            return caughtUp;
        }
        finally
        {
            _passGate.Release();
        }
    }

    // Every successful scan replaces the list, including scans with no new data
    // and no change in live bindings. Only a failed read can carry a login over.
    private void RememberLogins(List<T3Home> homes, List<ConfigState> configs, HashSet<string> ambiguous)
    {
        var bindings = _store.CapturePools().Bindings!;
        List<InstanceLogin> next = [];
        void Remember(ConfigState config, ClaudeQuotaSignalStore.NativeLogin login, ClaudeQuotaSignalStore.NativePlan? profile)
        {
            foreach (var root in config.InstanceRoots[login.Instance])
                next.Add(new(root, config.ClaudeJsonPath, login, profile));
        }
        foreach (var login in bindings.Logins)
        {
            var config = configs.First(c => c.InstanceRoots.ContainsKey(login.Instance));
            Remember(config, login, bindings.Profiles?.GetValueOrDefault(login));
        }
        if (_loginScan is { } prior)
        {
            var carried = new HashSet<string>(StringComparer.Ordinal);
            foreach (var last in prior.Instances)
            {
                var name = last.Login.Instance;
                if (ambiguous.Contains(name)) continue;
                var config = configs.Find(c => c.InstanceRoots.ContainsKey(name));
                if (config is not null && !StringComparer.OrdinalIgnoreCase.Equals(config.ClaudeJsonPath, last.ClaudeJsonPath))
                    continue;
                // The same instance and file can change declaring homes during a
                // read error. Carry it once to all of this scan's declarations.
                if (config is { Current: null, Location.Exists: true } && carried.Add(name))
                    Remember(config, last.Login, last.Profile);

                // Only a failed settings read can also keep an unseen declaration.
                if (!homes.Exists(h => h.SettingsUnreadable && StringComparer.OrdinalIgnoreCase.Equals(h.Root, last.T3Root)))
                    continue;
                // An alias can still expose a deletion, logout or switch in the same file.
                config ??= configs.Find(c => StringComparer.OrdinalIgnoreCase.Equals(c.ClaudeJsonPath, last.ClaudeJsonPath));
                if (config is { Location.Exists: false }) continue;
                if (config?.Current is { } current
                    && !last.Matches(current.OauthAccountHash, current.OauthOrgHash, current.PlanType, current.RateLimitTier)) continue;
                next.Add(last);
            }
        }
        _loginScan = new(bindings, next);
    }

    private sealed class ConfigState
    {
        public required string Directory { get; init; }
        public required string ClaudeJsonPath { get; init; }
        public required string BackupDirectory { get; init; }
        public Dictionary<string, List<string>> InstanceRoots { get; } = new(StringComparer.Ordinal);
        public IEnumerable<string> Instances => InstanceRoots.Keys;
        public required string Label { get; set; }
        public ClaudeConfigSnapshot? Current { get; set; }
        public string? CurrentObservationKey { get; set; }
        public List<ClaudeConfigSnapshot> Backups { get; } = [];
        public ClaudeQuotaConfigLocation Location { get; set; } = null!;
    }

    private sealed record T3Home(string Root, string LogDirectory, Dictionary<string, string?> ClaudeInstances, bool SettingsUnreadable);

    private List<T3Home> DiscoverT3Homes(List<string> issues)
    {
        var result = new List<T3Home>();
        var roots = _options.T3Homes
            .Where(static root => !string.IsNullOrWhiteSpace(root))
            .Select(static root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(ExpandHome(root))))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (_options.Fixture is not null && !_options.Fixture.AllowsSourcePath(root))
            {
                issues.Add("Fixture T3 source path is not readable.");
                continue;
            }
            if (!Directory.Exists(root))
            {
                continue;
            }

            var instances = new Dictionary<string, string?>(StringComparer.Ordinal);
            var unreadable = false;
            var settingsPath = Path.Combine(root, "userdata", "settings.json");
            if (File.Exists(settingsPath))
            {
                try
                {
                    using var settings = JsonDocument.Parse(ReadShared(settingsPath));
                    if (settings.RootElement.TryGetProperty("providerInstances", out var providers)
                        && providers.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var instance in providers.EnumerateObject())
                        {
                            if (instance.Value.ValueKind != JsonValueKind.Object
                                || !instance.Value.TryGetProperty("driver", out var driver)
                                || driver.ValueKind != JsonValueKind.String
                                || driver.GetString() != "claudeAgent"
                                || ClaudeQuotaSignalKeys.SafeLabel(instance.Name) is not { } name)
                            {
                                continue;
                            }

                            if (_options.Fixture is { } fixture)
                            {
                                var (directory, _, issue) = fixture.ResolveProviderHome(instance.Value, "claudeAgent");
                                if (directory is not null) instances[name] = directory;
                                else if (issue is not null) issues.Add(issue);
                            }
                            else
                            {
                                instances[name] = ConfigDirectoryOf(instance.Value);
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
                {
                    unreadable = true;
                    issues.Add($"T3 设置无法读取（{exception.GetType().Name}），实例到账户的映射暂缺。");
                }
            }

            result.Add(new T3Home(root, Path.Combine(root, "userdata", "logs", "provider"), instances, unreadable));
        }

        return result;
    }

    /// <summary>The config directory T3 gives an instance: homePath, else its CLAUDE_CONFIG_DIR entry, else the default.</summary>
    private static string? ConfigDirectoryOf(JsonElement instance)
    {
        if (instance.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
            && config.TryGetProperty("homePath", out var home) && home.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(home.GetString()))
        {
            return ExpandHome(home.GetString()!);
        }

        if (instance.TryGetProperty("environment", out var environment) && environment.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in environment.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    && name.GetString() == "CLAUDE_CONFIG_DIR"
                    && entry.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return ExpandHome(value.GetString()!);
                }
            }
        }

        return null;
    }

    private static string ExpandHome(string path)
    {
        var trimmed = path.Trim();
        if (trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            trimmed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                trimmed.Length > 2 ? trimmed[2..] : string.Empty);
        }

        return trimmed;
    }

    private List<ConfigState> DiscoverConfigs(IReadOnlyList<T3Home> homes, List<string> issues)
    {
        var configs = new List<ConfigState>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ClaudeConfigSnapshot? ReadConfig(string path)
        {
            seenFiles.Add(path);
            var file = new FileInfo(CheckedSource(path));
            var stamp = (file.Length, file.LastWriteTimeUtc);
            if (_configFiles.TryGetValue(path, out var last) && (last.Length, last.Write) == stamp)
                return last.Snapshot;
            var parsed = ClaudeQuotaSignalParsers.ParseClaudeConfig(ReadShared(path), _identities);
            if (parsed != null) _configFiles[path] = (stamp.Length, stamp.LastWriteTimeUtc, parsed);
            else _configFiles.Remove(path);
            return parsed;
        }

        ConfigState Add(string directory, string label, string? claudeJson = null, string? backups = null)
        {
            var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var existing = configs.Find(config => string.Equals(config.Directory, full, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            var state = new ConfigState
            {
                Directory = full,
                ClaudeJsonPath = claudeJson ?? Path.Combine(full, ".claude.json"),
                BackupDirectory = backups ?? Path.Combine(full, "backups"),
                Label = label
            };
            configs.Add(state);
            return state;
        }

        var defaultDirectory = _options.DefaultConfigDirectory;
        if (defaultDirectory is not null)
            Add(defaultDirectory, "home", _options.DefaultClaudeJsonPath, Path.Combine(defaultDirectory, "backups"));
        foreach (var home in homes)
        {
            foreach (var (instance, directory) in home.ClaudeInstances)
            {
                var state = directory is null && defaultDirectory is not null
                    ? Add(defaultDirectory, "home", _options.DefaultClaudeJsonPath, Path.Combine(defaultDirectory, "backups"))
                    : directory is null ? null : Add(directory, "t3:" + instance);
                if (state is null) continue;
                if (!state.InstanceRoots.TryGetValue(instance, out var roots))
                    state.InstanceRoots[instance] = roots = [];
                roots.Add(home.Root);
            }
        }

        var extra = 0;
        foreach (var directory in _options.ExtraConfigDirectories)
        {
            Add(directory, "env:" + (++extra).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        foreach (var config in configs)
        {
            var exists = SourceFileExists(config.ClaudeJsonPath);
            string? issue = null;
            if (exists)
            {
                try
                {
                    config.Current = ReadConfig(config.ClaudeJsonPath);
                    if (config.Current is null)
                    {
                        issue = ".claude.json 无法解析";
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    issue = $".claude.json 无法读取（{exception.GetType().Name}）";
                }

                if (SourceDirectoryExists(config.BackupDirectory))
                {
                    try
                    {
                        foreach (var backup in Directory.EnumerateFiles(CheckedSource(config.BackupDirectory), ".claude.json.backup*")
                                     .OrderBy(static path => path, StringComparer.Ordinal))
                        {
                            try
                            {
                                if (ReadConfig(backup) is { } parsed)
                                {
                                    config.Backups.Add(parsed);
                                }
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                            {
                            }
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            var current = config.Current;
            var accountsSeen = config.Backups.Select(static backup => backup.OauthAccountHash)
                .Append(current?.OauthAccountHash)
                .Where(static account => account is not null)
                .Distinct(StringComparer.Ordinal)
                .Count();
            config.Location = new ClaudeQuotaConfigLocation(
                config.Label,
                config.Instances.ToArray(),
                exists,
                current?.OauthAccountHash,
                current?.OauthOrgHash,
                current?.PlanType,
                current?.RateLimitTier,
                current?.CachedAccountHash,
                current?.FetchedAtMs is { } fetched ? DateTimeOffset.FromUnixTimeMilliseconds(fetched) : null,
                accountsSeen,
                issue ?? (exists ? null : "没有 .claude.json"));
            if (issue is not null)
            {
                issues.Add($"{config.Label}：{issue}");
            }
        }

        foreach (var stale in _configFiles.Keys.Where(path => !seenFiles.Contains(path)).ToArray())
            _configFiles.Remove(stale);
        return configs;
    }

    private async Task<long> CollectConfigSnapshotsAsync(
        IReadOnlyList<ConfigState> configs,
        List<ClaudeQuotaLink> links,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        long added = 0;
        foreach (var config in configs.OrderBy(config => config.Label == "home"))
        {
            var snapshots = config.Backups.Append(config.Current).OfType<ClaudeConfigSnapshot>()
                .OrderBy(snapshot => snapshot.FetchedAtMs).ToArray();
            var profiles = snapshots.Select(snapshot => ClaudeQuotaSignalRecords.FromProfile(snapshot, config.Label, now))
                .OfType<ClaudeQuotaRecord>().ToArray();
            var result = await _store.InsertAsync(profiles, cancellationToken);
            added += result.Observations;
            Count(ClaudeQuotaSources.ClaudeConfigProfile, result.Observations);

            // Replaying a backup is free of side effects; distinct fetches are
            // evidence even on a plateau, notably at an account switch.
            var latest = await _store.GetLatestConfigSnapshotAsync(config.Label, cancellationToken);
            var records = new List<ClaudeQuotaRecord>();
            DateTimeOffset? previous = latest?.ObservedAt;
            foreach (var snapshot in snapshots.Where(s => s.HasUsage))
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.FetchedAtMs!.Value);
                var record = ClaudeQuotaSignalRecords.FromConfigSnapshot(snapshot, config.Label,
                    previous < at ? previous : null, now)!;
                records.Add(record);
                previous = at;
                if (config.Label == "home" || snapshot.CachedAccountHash is not { } account
                    || account != snapshot.OauthAccountHash || snapshot.OauthOrgHash is not { } org) continue;
                if (ReferenceEquals(snapshot, config.Current)) config.CurrentObservationKey = record.Observation.ObservationKey;
                foreach (var instance in config.Instances)
                    links.Add(new(instance, account, org, at, "claude_json_snapshot"));
            }
            result = await _store.InsertAsync(records, cancellationToken);
            added += result.Observations;
            Count(ClaudeQuotaSources.ClaudeConfigCache, result.Observations);
        }
        return added;
    }

    private sealed record LogCursor(long Offset, int HeadLength, string Head);

    private sealed class LogDirectoryState
    {
        public SourceFileTiering Tiering { get; } =
            new(LogFullRoundInterval, LogHotFileWindow, unlistedNameForcesFull: false);

        public int Files { get; set; }

        public bool CaughtUp { get; set; } = true;
    }

    private sealed class LogScanState
    {
        public byte[]? Buffer;
        public long Budget;
        public long BytesRead;
        public int ParsedCount;
        public bool CaughtUp = true;
        public readonly List<ClaudeTurnResult> Results = [];
    }

    private readonly record struct LogFileStep(DateTime LastWriteUtc, bool Unfinished, bool BudgetExhausted);

    private LogDirectoryState GetLogDirectoryState(string logDirectory)
    {
        if (!_logDirectories.TryGetValue(logDirectory, out var state))
        {
            state = new LogDirectoryState();
            _logDirectories[logDirectory] = state;
        }
        return state;
    }

    private async Task<(ClaudeQuotaLogStatus Status, long Added)> CollectLogsAsync(
        T3Home home,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var homeKey = HomeKey(home.Root);
        if (!Directory.Exists(home.LogDirectory))
        {
            return (new ClaudeQuotaLogStatus(homeKey, false, 0, 0, 0, true), 0);
        }

        var cursorKey = CursorMetaPrefix + homeKey;
        // Rebuild the in-memory identity index and recover any holes on startup.
        var lastCursor = _scannedHomes.Contains(cursorKey) ? await _store.GetMetaAsync(cursorKey, cancellationToken) : null;
        var cursors = LoadCursors(lastCursor);
        var batch = new List<ClaudeQuotaRecord>();
        LogDirectoryState? directory = null;
        long startedMilliseconds = 0;
        var full = true;
        if (_options.ColdFileTiering)
        {
            directory = GetLogDirectoryState(home.LogDirectory);
            startedMilliseconds = _options.MonotonicMilliseconds();
            full = directory.Tiering.Begin(startedMilliseconds).Full;
        }

        var scan = new LogScanState { Budget = _options.LogByteBudgetPerPass };
        int files;
        var seen = new List<SourceFileSeen>();
        if (full)
        {
            string[] listed;
            try
            {
                listed = Directory.GetFiles(CheckedSource(home.LogDirectory), "events.*.log*");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                directory?.Tiering.RequireFull();
                return (new ClaudeQuotaLogStatus(homeKey, true, 0, 0, 0, false), 0);
            }

            Array.Sort(listed, StringComparer.Ordinal);
            files = listed.Length;
            // Every file present now keeps its cursor, including the ones this
            // pass leaves for the next because the byte budget ran out.
            var present = listed.Select(static path => ClaudeQuotaSignalKeys.ShortHash(Path.GetFileName(path))!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < listed.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = listed[index];
                var step = ProcessLogFile(path, cursors, batch, scan, now, directory?.Tiering);
                seen.Add(new SourceFileSeen(path, step.LastWriteUtc, step.Unfinished));
                if (step.BudgetExhausted)
                {
                    for (var rest = index + 1; rest < listed.Length; rest++)
                    {
                        seen.Add(new SourceFileSeen(listed[rest], default, Unfinished: true));
                    }
                    break;
                }
            }

            foreach (var stale in cursors.Keys.Where(name => !present.Contains(name)).ToArray())
            {
                cursors.Remove(stale);
            }
        }
        else
        {
            // A hot round never lists the directory: only the hot set left by
            // the last full round is checked, and the full-round conclusions stay.
            files = directory!.Files;
            foreach (var path in directory.Tiering.HotFiles.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var step = ProcessLogFile(path, cursors, batch, scan, now, directory.Tiering);
                if (step.BudgetExhausted) break;
            }
        }

        var cursorJson = JsonSerializer.Serialize(cursors);
        long added = 0;
        if (batch.Count != 0 || scan.Results.Count != 0 || lastCursor != cursorJson)
        {
            var published = await _store.InsertBatchAsync(batch, cursorKey, cursorJson, cancellationToken, scan.Results);
            Count(ClaudeQuotaSources.T3ProviderLog, published.Observations);
            added = published.Observations;
        }
        _scannedHomes.Add(cursorKey);
        if (directory is null)
        {
            return (new ClaudeQuotaLogStatus(homeKey, true, files, scan.BytesRead, scan.ParsedCount, scan.CaughtUp), added);
        }

        if (full)
        {
            directory.Files = files;
            directory.CaughtUp = scan.CaughtUp;
            directory.Tiering.CompleteFull(startedMilliseconds, DateTimeOffset.UtcNow.UtcDateTime, seen,
                completedMilliseconds: _options.MonotonicMilliseconds());
            // Only a full round can report the directory caught up again.
            if (!scan.CaughtUp) directory.Tiering.RequireFull();
        }
        // A hot round can take "caught up" away, never restore it.
        return (new ClaudeQuotaLogStatus(homeKey, true, directory.Files, scan.BytesRead, scan.ParsedCount,
            directory.CaughtUp && scan.CaughtUp), added);
    }

    // The per-file body shared by full and hot rounds: stat, cursor resume,
    // budget, read, parse and cursor update. Only a full round removes stale cursors.
    private LogFileStep ProcessLogFile(
        string path,
        Dictionary<string, LogCursor> cursors,
        List<ClaudeQuotaRecord> batch,
        LogScanState state,
        DateTimeOffset now,
        SourceFileTiering? tiering)
    {
        var name = ClaudeQuotaSignalKeys.ShortHash(Path.GetFileName(path))!;
        long length;
        DateTime lastWriteUtc;
        try
        {
            var info = new FileInfo(CheckedSource(path));
            length = info.Length;
            lastWriteUtc = info.LastWriteTimeUtc;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            tiering?.RequireFull();
            return new LogFileStep(default, Unfinished: true, BudgetExhausted: false);
        }

        cursors.TryGetValue(name, out var cursor);
        long start = 0;
        if (cursor is { Offset: >= 0 } && cursor.Offset <= length && HeadMatches(path, cursor))
        {
            start = cursor.Offset;
        }

        if (start >= length)
        {
            return new LogFileStep(lastWriteUtc, Unfinished: false, BudgetExhausted: false);
        }

        if (state.Budget <= 0)
        {
            state.CaughtUp = false;
            return new LogFileStep(lastWriteUtc, Unfinished: true, BudgetExhausted: true);
        }

        var events = new List<ClaudeRateLimitEvent>();
        long next;
        try
        {
            next = ReadEventLines(CheckedSource(path), start, Math.Min(state.Budget, length - start),
                events, out var reachedEnd, _identities, state.Buffer ??= new byte[LogChunkBytes], state.Results);
            state.CaughtUp &= reachedEnd || next >= length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            tiering?.RequireFull();
            return new LogFileStep(lastWriteUtc, Unfinished: true, BudgetExhausted: false);
        }

        state.Budget -= next - start;
        state.BytesRead += next - start;
        state.ParsedCount += events.Count;
        if (events.Count > 0)
        {
            var records = events
                .Select(@event => ClaudeQuotaSignalRecords.FromRateLimitEvent(
                    @event,
                    ClaudeQuotaSources.T3ProviderLog,
                    "log-" + name,
                    now))
                .ToArray();
            batch.AddRange(records);
        }

        var head = Head(path, out var headLength);
        cursors[name] = new LogCursor(next, headLength, head);
        // Stays hot through the next full round even if the writer never moves the write time.
        tiering?.MarkRead(path);
        return new LogFileStep(lastWriteUtc, Unfinished: next < length, BudgetExhausted: false);
    }

    /// <summary>
    /// Reads complete lines from <paramref name="start"/> and parses the ones
    /// that mention a rate_limit_event or the end of a turn. Returns the offset after the last
    /// complete line read; a line still being written is left for later.
    /// Lines longer than any of the two are skipped without being decoded.
    /// </summary>
    internal static long ReadEventLines(
        string path,
        long start,
        long maximumBytes,
        List<ClaudeRateLimitEvent> events,
        out bool reachedEnd,
        ClaudeQuotaIdentities identities,
        byte[]? scanBuffer = null,
        List<ClaudeTurnResult>? results = null)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = scanBuffer is { Length: > 0 } ? scanBuffer : new byte[(int)Math.Clamp(maximumBytes, 1, LogChunkBytes)];
        var pending = new MemoryStream();
        var discarding = false;
        var consumed = start;
        long read = 0;
        reachedEnd = false;
        while (read < maximumBytes)
        {
            var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, Math.Max(1, maximumBytes - read)));
            if (count <= 0)
            {
                reachedEnd = true;
                break;
            }

            read += count;
            var span = buffer.AsSpan(0, count);
            var position = 0;
            while (position < span.Length)
            {
                var newline = span[position..].IndexOf((byte)'\n');
                if (newline < 0)
                {
                    if (!discarding)
                    {
                        pending.Write(span[position..]);
                        if (pending.Length > MaximumResultLineBytes)
                        {
                            discarding = true;
                            pending.SetLength(0);
                        }
                    }

                    break;
                }

                var piece = span.Slice(position, newline);
                if (!discarding)
                {
                    ReadOnlyMemory<byte> line;
                    if (pending.Length > 0)
                    {
                        pending.Write(piece);
                        line = pending.GetBuffer().AsMemory(0, (int)pending.Length);
                    }
                    else
                    {
                        line = buffer.AsMemory(position, newline);
                    }

                    if (line.Length <= MaximumEventLineBytes
                        && ClaudeQuotaSignalParsers.MayContainRateLimitEvent(line.Span)
                        && ClaudeQuotaSignalParsers.ParseT3LogLine(Encoding.UTF8.GetString(line.Span), identities) is { } parsed)
                    {
                        events.Add(parsed);
                    }
                    else if (results is not null && line.Length <= MaximumResultLineBytes
                        && ClaudeQuotaSignalParsers.MayContainTurnResult(line.Span)
                        && ClaudeQuotaSignalParsers.ParseT3TurnResult(line) is { } result)
                    {
                        results.Add(result);
                    }
                }

                pending.SetLength(0);
                discarding = false;
                position += newline + 1;
                // This chunk starts at start + (read - count) in the file.
                consumed = start + (read - count) + position;
            }
        }

        if (stream.Position >= stream.Length)
        {
            reachedEnd = true;
        }

        return consumed;
    }

    private bool HeadMatches(string path, LogCursor cursor)
    {
        if (cursor.HeadLength is <= 0 or > HeadBytes) return cursor.Offset == 0;

        try
        {
            using var stream = new FileStream(CheckedSource(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (stream.Length < cursor.HeadLength)
            {
                return false;
            }

            Span<byte> bytes = stackalloc byte[cursor.HeadLength];
            stream.ReadExactly(bytes);
            return Convert.ToHexString(SHA256.HashData(bytes)) == cursor.Head;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string Head(string path, out int length)
    {
        try
        {
            using var stream = new FileStream(CheckedSource(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            length = (int)Math.Min(HeadBytes, stream.Length);
            Span<byte> bytes = stackalloc byte[length];
            stream.ReadExactly(bytes);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            length = 0;
            return string.Empty;
        }
    }

    private static Dictionary<string, LogCursor> LoadCursors(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, LogCursor>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, LogCursor>>(json);
            return stored is null
                ? new Dictionary<string, LogCursor>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, LogCursor>(stored, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, LogCursor>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string HomeKey(string root) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).ToLowerInvariant())))[..12]
            .ToLowerInvariant();

    private async Task<long> CollectSeedsAsync(
        DateTimeOffset now,
        List<string> issues,
        CancellationToken cancellationToken)
    {
        if (_options.SeedDirectory is not { } directory || !SourceDirectoryExists(directory))
        {
            return 0;
        }

        long added = 0;
        foreach (var path in Directory.EnumerateFiles(CheckedSource(directory), "*.csv").OrderBy(static path => path, StringComparer.Ordinal))
        {
            FileInfo info;
            try
            {
                info = new FileInfo(CheckedSource(path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (_seedFiles.TryGetValue(path, out var seen) && seen == (info.Length, info.LastWriteTimeUtc))
            {
                continue;
            }

            try
            {
                var text = Encoding.UTF8.GetString(ReadShared(path));
                var rows = ClaudeQuotaSignalParsers.ParseSeedCsv(text, _identities);
                var name = ClaudeQuotaSignalKeys.SafeLabel(Path.GetFileName(path)) ?? "seed.csv";
                var records = rows
                    .Select(row => ClaudeQuotaSignalRecords.FromRateLimitEvent(
                        row.Event,
                        ClaudeQuotaSources.T3SeedCsv,
                        name,
                        now))
                    .ToArray();
                var result = await _store.InsertAsync(records, cancellationToken);
                Count(ClaudeQuotaSources.T3SeedCsv, result.Observations);
                added += result.Observations;
                _seedFiles[path] = (info.Length, info.LastWriteTimeUtc);
                lock (_newBySource)
                {
                    _seedStatus.Add(new ClaudeQuotaSeedStatus(name, rows.Count, result.Observations, now));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                issues.Add($"种子文件无法读取（{exception.GetType().Name}）");
            }
        }

        return added;
    }

    private async Task<long> CollectDesktopAsync(
        List<ClaudeQuotaLink> links,
        DateTimeOffset now,
        List<string> issues,
        CancellationToken cancellationToken)
    {
        if (_options.DesktopDataRoot is not { } root || !SourceDirectoryExists(root))
        {
            return 0;
        }

        long added = 0;
        IEnumerable<string> profiles;
        try
        {
            profiles = SourceDirectories(root).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        var owners = DesktopOwners(profiles);
        foreach (var profile in profiles)
        {
            var path = Path.Combine(profile, "plan-usage-history.json");
            if (!SourceFileExists(path))
            {
                continue;
            }

            try
            {
                var samples = ClaudeQuotaSignalParsers.ParseDesktopHistory(ReadShared(path), _identities);
                ObserveDesktop(profile, samples, owners, links, now);
                var records = samples
                    .Select(sample => ClaudeQuotaSignalRecords.FromDesktopSample(sample, now))
                    .ToArray();
                var result = await _store.InsertAsync(records, cancellationToken);
                Count(ClaudeQuotaSources.DesktopPlanHistory, result.Observations);
                added += result.Observations;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                issues.Add($"Desktop 用量历史无法读取（{exception.GetType().Name}）");
            }
        }

        return added;
    }

    private Dictionary<string, HashSet<string>> DesktopOwners(IEnumerable<string> profiles)
    {
        var result = new Dictionary<string, HashSet<string>>();
        foreach (var profile in profiles)
        {
            var root = Path.Combine(profile, "claude-code-sessions");
            if (!SourceDirectoryExists(root)) continue;
            foreach (var accountDir in SourceDirectories(root))
            {
                if (_identities.Account(Path.GetFileName(accountDir)) is not { } account) continue;
                foreach (var orgDir in SourceDirectories(accountDir))
                {
                    if (_identities.Organization(Path.GetFileName(orgDir)) is not { } org
                        || !Directory.EnumerateFiles(CheckedSource(orgDir), "*.json")
                            .Any(path => _options.Fixture is null || _options.Fixture.AllowsSourcePath(path))) continue;
                    if (!result.TryGetValue(org, out var set)) result[org] = set = [];
                    set.Add(account);
                    if (set.Count > 1) _ambiguousOrganizations.Add(org);
                }
            }
        }
        return result;
    }

    // Today's account must never own yesterday's history. Only record a
    // contemporaneous sample bracketed by the same, unchanged Desktop config.
    private void ObserveDesktop(string profile, IReadOnlyList<ClaudeDesktopUsageSample> samples,
        Dictionary<string, HashSet<string>> owners, List<ClaudeQuotaLink> links, DateTimeOffset now)
    {
        var path = Path.Combine(profile, "config.json");
        if (!SourceFileExists(path))
        {
            _desktopContexts.Remove(profile);
            return;
        }
        var write = File.GetLastWriteTimeUtc(path);
        string? active = null;
        try
        {
            using var config = JsonDocument.Parse(ReadShared(path));
            if (config.RootElement.ValueKind == JsonValueKind.Object
                && config.RootElement.TryGetProperty("lastKnownAccountUuid", out var current)
                && current.ValueKind == JsonValueKind.String)
                active = _identities.Account(current.GetString());
        }
        catch (JsonException) { }
        if (active is not null && _desktopContexts.TryGetValue(profile, out var old)
            && old.Account == active && old.WriteTime == write)
        {
            foreach (var sample in samples)
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(sample.SampleMs);
                if (at <= old.At || at > now || sample.OrgHash is not { } org
                    || !owners.TryGetValue(org, out var possible) || possible.Count != 1 || !possible.Contains(active))
                    continue;
                links.Add(new("desktop:" + org, active, org, at, "reset_phase"));
            }
        }
        _desktopContexts[profile] = (now, write, active);
    }

    private async Task<long> CollectLimitEventsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var notices = await _store.ReadLimitEventsAsync(_identities, cancellationToken);
        var records = notices.Select(notice => ClaudeQuotaSignalRecords.FromLimitEvent(notice, now)).ToArray();
        var result = await _store.InsertAsync(records, cancellationToken);
        Count(ClaudeQuotaSources.TranscriptLimitEvent, result.Observations);
        return result.Observations;
    }

    private void Count(string source, int observations)
    {
        if (observations <= 0)
        {
            return;
        }

        lock (_newBySource)
        {
            _newBySource[source] = _newBySource.GetValueOrDefault(source) + observations;
        }
    }

    private string CheckedSource(string path) => _options.Fixture?.RequireSourcePath(path) ?? path;

    private bool SourceDirectoryExists(string path) =>
        (_options.Fixture is null || _options.Fixture.AllowsSourcePath(path)) && Directory.Exists(path);

    private bool SourceFileExists(string path) =>
        (_options.Fixture is null || _options.Fixture.AllowsSourcePath(path)) && File.Exists(path);

    private IEnumerable<string> SourceDirectories(string path)
    {
        var directories = Directory.EnumerateDirectories(CheckedSource(path));
        return _options.Fixture is { } fixture ? directories.Where(fixture.AllowsSourcePath) : directories;
    }

    private byte[] ReadShared(string path)
    {
        using var stream = new FileStream(CheckedSource(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 64L * 1024 * 1024)
        {
            throw new IOException("File too large for a settings or history file.");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
