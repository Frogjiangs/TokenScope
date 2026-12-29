using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TokenScope.Core.Contracts;

namespace TokenScope.Core.Domain;

public sealed record ProjectIdentity(
    string ProjectId,
    string DisplayName,
    string? ObservedPath,
    string Source,
    string Confidence)
{
    public string? CanonicalDisplayName { get; init; }

    public string? RepositoryId { get; init; }

    public string? RepositoryDisplayName { get; init; }

    public string? WorktreeId { get; init; }

    public string? WorktreeDisplayName { get; init; }

    public string? DisplayAlias { get; init; }

    public string? WorktreeDisplayAlias { get; init; }

    public string? RepositoryDisplayAlias { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}

public static partial class ProjectIdentityResolver
{
    public const string ContractId =
        CodexSemanticContract.ProjectIdentityContractId;
    private const int MaximumGitAncestorChecks = 16;
    private const int MaximumGitRootCacheEntries = 2048;
    private const int MaximumProjectRootCacheEntries = 2048;
    private const long NegativeCacheTtlMilliseconds = 30_000;

    private static readonly object GitRootCacheGate = new();
    private static readonly Dictionary<string, GitIdentityCacheEntry> GitRootCache =
        new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
    private static readonly Queue<string> GitRootCacheOrder = new();
    private static readonly Dictionary<string, ProjectRootCacheEntry> ProjectRootCache =
        new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
    private static readonly Queue<string> ProjectRootCacheOrder = new();
    private static readonly string[] ProjectManifestNames =
    [
        "package.json",
        "pnpm-workspace.yaml",
        "pyproject.toml",
        "requirements.txt",
        "requirements.in",
        "setup.py",
        "setup.cfg",
        "Pipfile",
        "poetry.lock",
        "uv.lock",
        "Cargo.toml",
        "go.mod",
        "pom.xml",
        "build.gradle",
        "build.gradle.kts",
        "gradlew",
        "composer.json",
        "Gemfile",
        "mix.exs",
        "deno.json",
        "deno.jsonc",
        "pubspec.yaml",
        "Package.swift",
        "build.zig",
        "CMakeLists.txt",
        "Makefile",
        "justfile",
        "WORKSPACE",
        "WORKSPACE.bazel",
        "MODULE.bazel",
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Packages.props",
        "compose.yaml",
        "compose.yml",
        "docker-compose.yaml",
        "docker-compose.yml"
    ];

    public const string UnattributedDisplayName = "未归属项目";
    public const string ObservedCwdSource = "observed_cwd";
    public const string GitWorktreeSource = "git_worktree";
    public const string ProjectManifestSource = "project_manifest";
    public const string SessionMetadataSource = "session_metadata";
    public const string UnknownSource = "unknown";
    public const string HighConfidence = "high";
    public const string LowConfidence = "low";
    public const string UnknownConfidence = "unknown";

    private static readonly HashSet<string> GenericDirectoryNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "anonymous",
            "code",
            "projects",
            "src",
            "temp",
            "tmp",
            "untitled",
            "workspace"
        };

    public static ProjectIdentity Resolve(
        string? projectPath,
        string sessionId,
        string? projectName = null) =>
        Resolve(projectPath, sessionId, projectName, folders: null);

    /// <summary>
    /// Which folders hold a project file, for the paths of one query. They share
    /// most of their parents, and one folder takes about thirty questions to the
    /// disk. The first page of tasks asked 45 folders 271 times, for a second,
    /// whenever nobody had looked for half a minute.
    /// </summary>
    internal sealed class FolderLookups
    {
        private readonly Dictionary<string, bool> _answers = new(GitRootCache.Comparer);

        /// <summary>Not later than any answer that is held.</summary>
        internal long Since { get; private set; } = Environment.TickCount64;

        internal int Asked { get; private set; }

        internal bool HasProjectManifest(string directory)
        {
            if (Environment.TickCount64 - Since >= NegativeCacheTtlMilliseconds)
            {
                _answers.Clear();
                Since = Environment.TickCount64;
            }

            if (!_answers.TryGetValue(directory, out var answer))
            {
                Asked++;
                answer = ProjectIdentityResolver.HasProjectManifest(directory);
                _answers[directory] = answer;
            }

            return answer;
        }
    }

    internal static ProjectIdentity Resolve(
        string? projectPath,
        string sessionId,
        string? projectName,
        FolderLookups? folders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (!TryNormalizePath(projectPath, out var observedPath))
        {
            var nameOnlyDisplayName = NormalizeDisplayName(projectName);
            if (nameOnlyDisplayName is not null)
            {
                return CreateNameOnlyIdentity(nameOnlyDisplayName);
            }

            return CreateUnknown(sessionId);
        }

        var gitIdentity = TryFindGitIdentity(observedPath);
        var projectRoot = TryFindProjectRoot(
            observedPath,
            gitIdentity?.WorktreeRootPath,
            folders);
        if (projectRoot is not null
            && (gitIdentity is null
                || !PathsEqual(
                    projectRoot.RootPath,
                    gitIdentity.WorktreeRootPath)))
        {
            return CreateManifestProjectIdentity(
                projectRoot,
                observedPath,
                gitIdentity);
        }

        if (gitIdentity is not null)
        {
            return CreateGitIdentity(gitIdentity, observedPath);
        }

        var meaningfulCandidate = FindMeaningfulCandidate(observedPath);
        var explicitDisplayName = NormalizeDisplayName(projectName);
        if (explicitDisplayName is not null)
        {
            var identityRootPath =
                FindNamedAncestor(observedPath, explicitDisplayName)
                ?? meaningfulCandidate?.Path
                ?? observedPath;
            return CreatePathIdentity(
                identityRootPath,
                observedPath,
                explicitDisplayName);
        }

        if (meaningfulCandidate is not null)
        {
            return CreatePathIdentity(
                meaningfulCandidate.Path,
                observedPath,
                meaningfulCandidate.DisplayName);
        }

        return CreateUnknown(sessionId, observedPath);
    }

    public static void InvalidateCache(string? projectPath)
    {
        if (!TryNormalizePath(projectPath, out var observedPath))
        {
            return;
        }

        lock (GitRootCacheGate)
        {
            GitRootCache.Remove(observedPath);
            ProjectRootCache.Remove(observedPath);
        }
    }

    internal static string NormalizeObservedPathForComparison(string projectPath)
    {
        if (TryNormalizePath(projectPath, out var normalized))
        {
            return OperatingSystem.IsWindows()
                ? normalized.ToUpperInvariant()
                : normalized;
        }

        var fallback = projectPath.Trim()
            .Normalize(NormalizationForm.FormC)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return OperatingSystem.IsWindows()
            ? fallback.ToUpperInvariant()
            : fallback;
    }

    private static MeaningfulPathCandidate? FindMeaningfulCandidate(string startPath)
    {
        var candidatePath = startPath;
        while (!string.IsNullOrWhiteSpace(candidatePath))
        {
            var candidateName = NormalizeDisplayName(Path.GetFileName(candidatePath));
            if (candidateName is not null)
            {
                return new MeaningfulPathCandidate(candidatePath, candidateName);
            }

            var parent = Path.GetDirectoryName(candidatePath);
            if (string.IsNullOrWhiteSpace(parent)
                || string.Equals(parent, candidatePath, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            candidatePath = TrimTrailingSeparators(parent);
        }

        return null;
    }

    private static string? FindNamedAncestor(
        string startPath,
        string displayName)
    {
        var candidatePath = startPath;
        for (var checkedAncestors = 0;
             checkedAncestors < MaximumGitAncestorChecks
             && !string.IsNullOrWhiteSpace(candidatePath);
             checkedAncestors++)
        {
            var candidateName = NormalizeDisplayName(Path.GetFileName(candidatePath));
            if (string.Equals(
                    candidateName,
                    displayName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return candidatePath;
            }

            var parent = Path.GetDirectoryName(candidatePath);
            if (string.IsNullOrWhiteSpace(parent)
                || PathsEqual(parent, candidatePath))
            {
                break;
            }

            candidatePath = TrimTrailingSeparators(parent);
        }

        return null;
    }

    private static GitIdentity? TryFindGitIdentity(string observedPath)
    {
        lock (GitRootCacheGate)
        {
            if (GitRootCache.TryGetValue(observedPath, out var cached)
                && (!cached.IsNegative
                    || cached.ExpiresAtTick > Environment.TickCount64))
            {
                return cached.Identity;
            }

            GitRootCache.Remove(observedPath);
        }

        var lookup = FindGitIdentityUncached(observedPath);
        if (!lookup.Cacheable)
        {
            return lookup.Identity;
        }

        lock (GitRootCacheGate)
        {
            if (GitRootCache.TryGetValue(observedPath, out var cached)
                && (!cached.IsNegative
                    || cached.ExpiresAtTick > Environment.TickCount64))
            {
                return cached.Identity;
            }

            GitRootCache.Remove(observedPath);
            while (GitRootCache.Count >= MaximumGitRootCacheEntries
                   && GitRootCacheOrder.TryDequeue(out var oldestPath))
            {
                GitRootCache.Remove(oldestPath);
            }

            GitRootCache[observedPath] = new GitIdentityCacheEntry(
                lookup.Identity,
                lookup.Identity is null
                    ? Environment.TickCount64 + NegativeCacheTtlMilliseconds
                    : long.MaxValue);
            GitRootCacheOrder.Enqueue(observedPath);
        }

        return lookup.Identity;
    }

    private static ProjectRootDescriptor? TryFindProjectRoot(
        string observedPath,
        string? gitWorktreeRoot,
        FolderLookups? folders)
    {
        lock (GitRootCacheGate)
        {
            if (ProjectRootCache.TryGetValue(observedPath, out var cached)
                && (!cached.IsNegative
                    || cached.ExpiresAtTick > Environment.TickCount64))
            {
                return cached.Root;
            }

            ProjectRootCache.Remove(observedPath);
        }

        var lookup = FindProjectRootUncached(observedPath, gitWorktreeRoot, folders);
        if (!lookup.Cacheable)
        {
            return lookup.Root;
        }

        lock (GitRootCacheGate)
        {
            if (ProjectRootCache.TryGetValue(observedPath, out var cached)
                && (!cached.IsNegative
                    || cached.ExpiresAtTick > Environment.TickCount64))
            {
                return cached.Root;
            }

            ProjectRootCache.Remove(observedPath);
            while (ProjectRootCache.Count >= MaximumProjectRootCacheEntries
                   && ProjectRootCacheOrder.TryDequeue(out var oldestPath))
            {
                ProjectRootCache.Remove(oldestPath);
            }

            ProjectRootCache[observedPath] = new ProjectRootCacheEntry(
                lookup.Root,
                lookup.Root is null
                    ? (folders?.Since ?? Environment.TickCount64) + NegativeCacheTtlMilliseconds
                    : long.MaxValue);
            ProjectRootCacheOrder.Enqueue(observedPath);
        }

        return lookup.Root;
    }

    private static ProjectRootLookup FindProjectRootUncached(
        string observedPath,
        string? gitWorktreeRoot,
        FolderLookups? folders)
    {
        var candidatePath = observedPath;
        try
        {
            for (var checkedAncestors = 0;
                 checkedAncestors < MaximumGitAncestorChecks
                 && !string.IsNullOrWhiteSpace(candidatePath);
                 checkedAncestors++)
            {
                if (folders?.HasProjectManifest(candidatePath)
                    ?? HasProjectManifest(candidatePath))
                {
                    var displayName =
                        NormalizeDisplayName(Path.GetFileName(candidatePath));
                    if (displayName is not null)
                    {
                        return new ProjectRootLookup(
                            new ProjectRootDescriptor(candidatePath, displayName),
                            true);
                    }
                }

                if (gitWorktreeRoot is not null
                    && PathsEqual(candidatePath, gitWorktreeRoot))
                {
                    break;
                }

                var parent = Path.GetDirectoryName(candidatePath);
                if (string.IsNullOrWhiteSpace(parent)
                    || PathsEqual(parent, candidatePath))
                {
                    break;
                }

                candidatePath = TrimTrailingSeparators(parent);
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException
                or PathTooLongException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
        {
            return new ProjectRootLookup(null, false);
        }

        return new ProjectRootLookup(null, true);
    }

    private static bool HasProjectManifest(string directory)
    {
        if (ProjectManifestNames.Any(
                name => File.Exists(Path.Combine(directory, name))))
        {
            return true;
        }

        return Directory.EnumerateFiles(
                directory,
                "*.sln",
                SearchOption.TopDirectoryOnly)
            .Concat(
                Directory.EnumerateFiles(
                    directory,
                    "*.slnx",
                    SearchOption.TopDirectoryOnly))
            .Concat(
                Directory.EnumerateFiles(
                    directory,
                    "*.*proj",
                    SearchOption.TopDirectoryOnly))
            .Any();
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(
            NormalizeObservedPathForComparison(left),
            NormalizeObservedPathForComparison(right),
            StringComparison.Ordinal);
    }

    private static GitIdentityLookup FindGitIdentityUncached(string observedPath)
    {
        var candidatePath = observedPath;
        try
        {
            for (var checkedAncestors = 0;
                 checkedAncestors < MaximumGitAncestorChecks
                 && !string.IsNullOrWhiteSpace(candidatePath);
                 checkedAncestors++)
            {
                var markerPath = Path.Combine(candidatePath, ".git");
                if (Directory.Exists(markerPath))
                {
                    return new GitIdentityLookup(
                        CreateGitIdentityDescriptor(
                            candidatePath,
                            markerPath),
                        true);
                }

                if (File.Exists(markerPath))
                {
                    var gitDirectory = ReadLinkedWorktreeGitDirectory(
                        candidatePath,
                        markerPath);
                    if (gitDirectory is null)
                    {
                        return new GitIdentityLookup(null, false);
                    }

                    var commonGitDirectory =
                        ResolveCommonGitDirectory(gitDirectory);
                    return new GitIdentityLookup(
                        CreateGitIdentityDescriptor(
                            candidatePath,
                            commonGitDirectory),
                        true);
                }

                var parent = Path.GetDirectoryName(candidatePath);
                if (string.IsNullOrWhiteSpace(parent)
                    || string.Equals(
                        parent,
                        candidatePath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                candidatePath = TrimTrailingSeparators(parent);
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException
                or PathTooLongException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
        {
            // Project identity must remain available even when an ancestor cannot
            // be inspected. Do not cache this transient failure.
            return new GitIdentityLookup(null, false);
        }

        return new GitIdentityLookup(null, true);
    }

    private static string? ReadLinkedWorktreeGitDirectory(
        string worktreeRoot,
        string markerPath)
    {
        using var reader = new StreamReader(
            markerPath,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        var firstLine = reader.ReadLine();
        const string prefix = "gitdir:";
        if (firstLine is null
            || !firstLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = firstLine[prefix.Length..].Trim();
        if (path.Length == 0)
        {
            return null;
        }

        return TrimTrailingSeparators(
            Path.GetFullPath(
                Path.IsPathFullyQualified(path)
                    ? path
                    : Path.Combine(worktreeRoot, path)));
    }

    private static string ResolveCommonGitDirectory(string gitDirectory)
    {
        var commonDirectoryFile = Path.Combine(gitDirectory, "commondir");
        if (!File.Exists(commonDirectoryFile))
        {
            return gitDirectory;
        }

        var path = File.ReadLines(commonDirectoryFile, Encoding.UTF8)
            .FirstOrDefault()
            ?.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            return gitDirectory;
        }

        return TrimTrailingSeparators(
            Path.GetFullPath(
                Path.IsPathFullyQualified(path)
                    ? path
                    : Path.Combine(gitDirectory, path)));
    }

    private static GitIdentity CreateGitIdentityDescriptor(
        string worktreeRoot,
        string commonGitDirectory)
    {
        var worktreeDisplayName =
            NormalizeDisplayName(Path.GetFileName(worktreeRoot))
            ?? "Git worktree";
        var repositoryRoot = string.Equals(
                Path.GetFileName(commonGitDirectory),
                ".git",
                StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(commonGitDirectory)
            : null;
        var repositoryDisplayName =
            NormalizeDisplayName(Path.GetFileName(repositoryRoot))
            ?? worktreeDisplayName;
        return new GitIdentity(
            worktreeRoot,
            commonGitDirectory,
            worktreeDisplayName,
            repositoryDisplayName);
    }

    private static ProjectIdentity CreateGitIdentity(
        GitIdentity identity,
        string observedPath)
    {
        var worktreeComparisonPath =
            NormalizeObservedPathForComparison(identity.WorktreeRootPath);
        var repositoryComparisonPath =
            NormalizeObservedPathForComparison(identity.CommonGitDirectory);
        var worktreeId =
            "p2w:" + Hash("tokenscope-project-worktree-v2\0" + worktreeComparisonPath);
        var repositoryId =
            "p2r:" + Hash("tokenscope-project-repository-v2\0" + repositoryComparisonPath);
        var worktreeDisplayName =
            string.Equals(
                identity.WorktreeDisplayName,
                "Git worktree",
                StringComparison.Ordinal)
                ? $"Git worktree · {ShortStableId(worktreeId)}"
                : identity.WorktreeDisplayName;
        var repositoryDisplayName =
            string.Equals(
                identity.RepositoryDisplayName,
                "Git worktree",
                StringComparison.Ordinal)
                ? $"Git repository · {ShortStableId(repositoryId)}"
                : identity.RepositoryDisplayName;
        var projectDisplayName =
            string.Equals(
                identity.RepositoryDisplayName,
                "Git worktree",
                StringComparison.Ordinal)
                ? worktreeDisplayName
                : repositoryDisplayName;
        return new ProjectIdentity(
            worktreeId,
            projectDisplayName,
            observedPath,
            GitWorktreeSource,
            HighConfidence)
        {
            CanonicalDisplayName = projectDisplayName,
            RepositoryId = repositoryId,
            RepositoryDisplayName = repositoryDisplayName,
            WorktreeId = worktreeId,
            WorktreeDisplayName = worktreeDisplayName
        };
    }

    private static ProjectIdentity CreateManifestProjectIdentity(
        ProjectRootDescriptor projectRoot,
        string observedPath,
        GitIdentity? gitIdentity)
    {
        var comparisonPath =
            NormalizeObservedPathForComparison(projectRoot.RootPath);
        var project = new ProjectIdentity(
            "p3:" + Hash("tokenscope-project-manifest-v3\0" + comparisonPath),
            projectRoot.DisplayName,
            observedPath,
            ProjectManifestSource,
            HighConfidence)
        {
            CanonicalDisplayName = projectRoot.DisplayName
        };
        if (gitIdentity is null)
        {
            return project;
        }

        var gitScope = CreateGitIdentity(gitIdentity, observedPath);
        return project with
        {
            RepositoryId = gitScope.RepositoryId,
            RepositoryDisplayName = gitScope.RepositoryDisplayName,
            WorktreeId = gitScope.WorktreeId,
            WorktreeDisplayName = gitScope.WorktreeDisplayName
        };
    }

    private static ProjectIdentity CreatePathIdentity(
        string identityRootPath,
        string observedPath,
        string displayName)
    {
        var comparisonPath = OperatingSystem.IsWindows()
            ? identityRootPath.ToUpperInvariant()
            : identityRootPath;
        return new ProjectIdentity(
            "p1:" + Hash("tokenscope-project-v1\0" + comparisonPath),
            displayName,
            observedPath,
            ObservedCwdSource,
            LowConfidence)
        {
            CanonicalDisplayName = displayName
        };
    }

    private static ProjectIdentity CreateNameOnlyIdentity(string displayName)
    {
        var normalizedName = displayName
            .Normalize(NormalizationForm.FormC)
            .ToUpperInvariant();
        return new ProjectIdentity(
            "p0:" + Hash("tokenscope-project-name-v1\0" + normalizedName),
            displayName,
            null,
            SessionMetadataSource,
            LowConfidence)
        {
            CanonicalDisplayName = displayName
        };
    }

    private static ProjectIdentity CreateUnknown(string sessionId, string? observedPath = null)
    {
        var projectId =
            "unknown:" + Hash("tokenscope-project-unknown-v1\0" + sessionId.Trim());
        var displayName = $"未归属 · {ShortStableId(projectId)}";
        return new ProjectIdentity(
            projectId,
            displayName,
            observedPath,
            UnknownSource,
            UnknownConfidence)
        {
            CanonicalDisplayName = displayName
        };
    }

    private static bool TryNormalizePath(string? projectPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return false;
        }

        try
        {
            var trimmed = projectPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return false;
            }

            normalized = TrimTrailingSeparators(
                Path.GetFullPath(trimmed)
                    .Normalize(NormalizationForm.FormC)
                    .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
            return !string.IsNullOrWhiteSpace(normalized);
        }
        catch (Exception exception) when (
            exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path);
        var minimumLength = string.IsNullOrEmpty(root) ? 0 : root.Length;
        var length = path.Length;
        while (length > minimumLength
               && (path[length - 1] == Path.DirectorySeparatorChar
                   || path[length - 1] == Path.AltDirectorySeparatorChar))
        {
            length--;
        }

        return path[..length];
    }

    private static string? NormalizeDisplayName(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        var trimmed = candidate.Trim().Normalize(NormalizationForm.FormC);
        if (trimmed.Contains(Path.DirectorySeparatorChar)
            || trimmed.Contains(Path.AltDirectorySeparatorChar)
            || trimmed.Contains(Path.VolumeSeparatorChar)
            || GenericDirectoryNames.Contains(trimmed)
            || IsOpaqueIdentifier(trimmed))
        {
            return null;
        }

        return trimmed;
    }

    private static bool IsOpaqueIdentifier(string value)
    {
        return Guid.TryParse(value, out _)
               || LongHexIdentifierRegex().IsMatch(value)
               || LongNumericIdentifierRegex().IsMatch(value);
    }

    private static string Hash(string value)
    {
        return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(value.Normalize(NormalizationForm.FormC))))
            .ToLowerInvariant();
    }

    private static string ShortStableId(string stableId)
    {
        var separator = stableId.IndexOf(':');
        var hash = separator >= 0 ? stableId[(separator + 1)..] : stableId;
        return hash[..Math.Min(8, hash.Length)].ToUpperInvariant();
    }

    [GeneratedRegex("^[0-9a-f]{16,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LongHexIdentifierRegex();

    [GeneratedRegex("^[0-9]{12,}$", RegexOptions.CultureInvariant)]
    private static partial Regex LongNumericIdentifierRegex();

    private sealed record MeaningfulPathCandidate(string Path, string DisplayName);

    private sealed record ProjectRootDescriptor(string RootPath, string DisplayName);

    private sealed record GitIdentity(
        string WorktreeRootPath,
        string CommonGitDirectory,
        string WorktreeDisplayName,
        string RepositoryDisplayName);

    private sealed record GitIdentityCacheEntry(
        GitIdentity? Identity,
        long ExpiresAtTick)
    {
        public bool IsNegative => Identity is null;
    }

    private sealed record ProjectRootCacheEntry(
        ProjectRootDescriptor? Root,
        long ExpiresAtTick)
    {
        public bool IsNegative => Root is null;
    }

    private readonly record struct GitIdentityLookup(
        GitIdentity? Identity,
        bool Cacheable);

    private readonly record struct ProjectRootLookup(
        ProjectRootDescriptor? Root,
        bool Cacheable);
}
