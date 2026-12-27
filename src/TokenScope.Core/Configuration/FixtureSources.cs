using System.Text.Json;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.IO;

namespace TokenScope.Core.Configuration;

/// <summary>Source paths for the explicit, offline edge-fixture launch.</summary>
public sealed class FixtureSources
{
    private const string StatusFileName = "fixture-sources.json";
    private static readonly JsonSerializerOptions StatusJson = new(JsonSerializerDefaults.Web);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private FixtureSources(string root)
    {
        Root = root;
        CodexHome = Path.Combine(root, "codex_home");
        T3Home = Path.Combine(root, "t3_home");
        ClaudeHome = Path.Combine(root, ".claude");
        DesktopDataRoot = Path.Combine(root, "Claude-Data");
    }

    public string Root { get; }
    public string CodexHome { get; }
    public string CodexSessionsRoot => Path.Combine(CodexHome, "sessions");
    public string CodexArchiveRoot => Path.Combine(CodexHome, "archived_sessions");
    public string CodexSessionIndex => Path.Combine(CodexHome, "session_index.jsonl");
    public string CodexConfig => Path.Combine(CodexHome, "config.toml");
    public string DecodedHistoryRoot => Path.Combine(Root, "history-decoded");
    public string T3Home { get; }
    public string T3Projection => Path.Combine(T3Home, "userdata", "statev2.sqlite");
    public string ClaudeHome { get; }
    public string ClaudeDefaultJson => Path.Combine(Root, ".claude.json");
    public string DesktopDataRoot { get; }
    public string QuotaSeedRoot => Path.Combine(Root, "claude-quota-seed");

    public FixtureSourceStatus Status => new(
        Root, CodexHome, CodexSessionsRoot, CodexArchiveRoot, CodexSessionIndex, CodexConfig,
        ClaudeHome, ClaudeDefaultJson, T3Home, T3Projection, DesktopDataRoot, QuotaSeedRoot);

    public static FixtureSources Open(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        EnsureNoLinkInAncestors(root);
        if (!Directory.Exists(root))
            throw new ArgumentException("--fixture-root must name an existing fixture directory.");

        // The generator creates ordinary files and directories. A junction
        // or symlink can point outside the fixture even with a contained path.
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            EnsureNoLinkInAncestors(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new ArgumentException("--fixture-root must not contain junctions or symbolic links.");
                if (attributes.HasFlag(FileAttributes.Directory))
                    pending.Push(entry);
            }
        }

        return new FixtureSources(root);
    }

    public ClaudeRootDiscoveryOptions ClaudeDiscoveryOptions() => new()
    {
        UserProfile = Root,
        T3Homes = [(T3Home, "fixture")],
        Fixture = this
    };

    public ClaudeQuotaSignalOptions ClaudeSignalOptions() => new()
    {
        DefaultConfigDirectory = ClaudeHome,
        DefaultClaudeJsonPath = ClaudeDefaultJson,
        T3Homes = [T3Home],
        DesktopDataRoot = DesktopDataRoot,
        SeedDirectory = QuotaSeedRoot,
        Fixture = this
    };

    /// <summary>
    /// T3 settings in the fixture may select a fixture subdirectory, never
    /// an inherited environment path, a machine home, or a linked directory.
    /// </summary>
    internal (string? Directory, string Via, string? Issue) ResolveProviderHome(
        JsonElement instance, string driver)
    {
        if (instance.ValueKind == JsonValueKind.Object
            && instance.TryGetProperty("config", out var config)
            && Text(config, "homePath") is { } home)
        {
            return WithinFixture(home, "homePath");
        }

        var key = driver == "codex" ? "CODEX_HOME" : "CLAUDE_CONFIG_DIR";
        if (instance.ValueKind == JsonValueKind.Object
            && instance.TryGetProperty("environment", out var environment)
            && environment.ValueKind == JsonValueKind.Array)
        {
            var variable = environment.EnumerateArray().LastOrDefault(entry => Text(entry, "name") == key);
            if (variable.ValueKind == JsonValueKind.Object)
            {
                if (variable.TryGetProperty("valueRedacted", out var redacted) && redacted.ValueKind == JsonValueKind.True)
                    return (null, "instance-environment", "夹具实例的配置目录未提供。");
                if (Text(variable, "value") is { } value)
                    return WithinFixture(value, "instance-environment");
            }
        }

        return (driver == "codex" ? CodexHome : ClaudeHome, "fixture-default", null);
    }

    private (string? Directory, string Via, string? Issue) WithinFixture(string value, string via)
    {
        var path = ClaudeProjectRootDiscovery.NormalizeDirectory(value, Root, out _);
        if (path is null || !Contains(path))
            return (null, via, "不读取夹具根之外的 T3 实例目录。");

        if (!AllowsSourcePath(path))
            return (null, via, "不读取通过链接指向的 T3 实例目录。");
        return (path, via, null);
    }

    private bool Contains(string path)
    {
        // Paths produced by the fixture use the spelling of Root. Do not
        // accept a case-folded sibling on a case-sensitive Windows directory.
        var prefix = Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar;
        return path == Root || path.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>Check at enumeration/open, including all intermediate directories and the leaf.</summary>
    public string RequireSourcePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Contains(fullPath))
            throw new UnauthorizedAccessException("Fixture source is outside --fixture-root.");
        EnsureNoLinkInAncestors(fullPath);
        return fullPath;
    }

    internal bool AllowsSourcePath(string path)
    {
        try { RequireSourcePath(path); return true; }
        catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
        { return false; }
    }

    internal string RequireProjectionPath(string path)
    {
        // SQLite can read the WAL and shared-memory files as well as the DB.
        RequireSourcePath(path + "-wal");
        RequireSourcePath(path + "-shm");
        RequireSourcePath(path + "-journal");
        return RequireSourcePath(path);
    }

    internal ISourceTreeAccess SourceTreeAccess => new FixtureSourceTreeAccess(this);

    public Stream OpenSource(string path) => SharedJsonlReader.OpenShared(RequireSourcePath(path));

    private sealed class FixtureSourceTreeAccess(FixtureSources fixture) : ISourceTreeAccess
    {
        private readonly PhysicalSourceTreeAccess _physical = new();

        public IReadOnlyList<string> GetFiles(string directory, string searchPattern) =>
            _physical.GetFiles(fixture.RequireSourcePath(directory), searchPattern);

        public IReadOnlyList<string> GetDirectories(string directory) =>
            _physical.GetDirectories(fixture.RequireSourcePath(directory));

        public FileAttributes GetAttributes(string path) => _physical.GetAttributes(fixture.RequireSourcePath(path));

        public FileInfo GetFileInfo(string path) => _physical.GetFileInfo(fixture.RequireSourcePath(path));
    }

    private static void EnsureNoLinkInAncestors(string path)
    {
        var components = new Stack<string>();
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            components.Push(current);
        while (components.TryPop(out var current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Fixture paths must not pass through junctions or symbolic links.");
        }
    }

    /// <summary>Do not attach fixture readers to a pre-existing ordinary or different fixture ledger.</summary>
    public static void ValidateDataDirectory(string? dataDirectory, FixtureSources? fixture)
    {
        if (dataDirectory is null) return;
        if (fixture is not null) EnsureNoLinkInAncestors(dataDirectory);
        var previous = ReadStatus(dataDirectory);
        if (previous is not null)
        {
            if (fixture is null)
                throw new ArgumentException("This is fixture data. Use the TokenScope desktop host with the original --fixture-root to write it.");
            if (!string.Equals(fixture.Root, previous.Root, PathComparison))
                throw new ArgumentException("Use the same --fixture-root for this data directory, or choose a fresh --data-dir.");
            return;
        }

        if (fixture is not null && (File.Exists(Path.Combine(dataDirectory, "tokenscope.db"))
            || File.Exists(Path.Combine(dataDirectory, "claude-code.db"))))
            throw new ArgumentException("--fixture-root requires a fresh --data-dir or a database from the same fixture.");
    }

    public void WriteStatus(string dataDirectory)
    {
        var target = Path.Combine(dataDirectory, StatusFileName);
        var temporary = target + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(Status, StatusJson));
        File.Move(temporary, target, overwrite: true);
    }

    public static FixtureSourceStatus? ReadStatus(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, StatusFileName);
        if (!File.Exists(path)) return null;
        var status = JsonSerializer.Deserialize<FixtureSourceStatus>(File.ReadAllText(path), StatusJson);
        return status is not null && !string.IsNullOrWhiteSpace(status.Root)
            ? status
            : throw new InvalidDataException("The fixture source status does not specify a root.");
    }

    private static string? Text(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim() : null;
}

public sealed record FixtureSourceStatus(
    string Root,
    string CodexHome,
    string CodexSessionsRoot,
    string CodexArchiveRoot,
    string CodexSessionIndex,
    string CodexConfig,
    string ClaudeHome,
    string ClaudeDefaultJson,
    string T3Home,
    string T3Projection,
    string DesktopDataRoot,
    string QuotaSeedRoot)
{
    public string Mode => "fixture";
    public string Label => "夹具模式";
    public bool LiveQuotaPolling => false;
    public bool LiveOtel => false;
    public bool DesktopWorker => false;
    public bool HostProcessSampling => false;
}
