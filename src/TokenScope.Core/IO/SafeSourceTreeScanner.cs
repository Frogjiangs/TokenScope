using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security;

namespace TokenScope.Core.IO;

public sealed record SourcePathStatus(
    string Scope,
    string Path,
    string Operation,
    string State,
    string? ErrorCode,
    string Message,
    int Attempts,
    int ConsecutiveFailures,
    DateTimeOffset LastAttemptAt,
    DateTimeOffset? FirstFailureAt,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? NextRetryAt,
    DateTimeOffset? RecoveredAt);

public sealed class SourcePathStatusRegistry
{
    private readonly ConcurrentDictionary<string, SourcePathStatus> _statuses =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _baseRetryDelay;
    private readonly TimeSpan _maximumRetryDelay;

    public SourcePathStatusRegistry(
        Func<DateTimeOffset>? clock = null,
        TimeSpan? baseRetryDelay = null,
        TimeSpan? maximumRetryDelay = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _baseRetryDelay = baseRetryDelay ?? TimeSpan.FromSeconds(5);
        _maximumRetryDelay = maximumRetryDelay ?? TimeSpan.FromMinutes(5);
        if (_baseRetryDelay <= TimeSpan.Zero
            || _maximumRetryDelay < _baseRetryDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(baseRetryDelay),
                "Retry delays must be positive and maximum must not be smaller than base.");
        }
    }

    public IReadOnlyList<SourcePathStatus> Snapshot()
    {
        return _statuses.Values
            .OrderByDescending(static status => status.State == "degraded")
            .ThenBy(static status => status.Scope, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static status => status.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static status => status.Operation, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public int RemovePath(string scope, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var normalizedPath = NormalizePath(path);
        var removed = 0;
        foreach (var pair in _statuses)
        {
            if (string.Equals(pair.Value.Scope, scope, StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    pair.Value.Path,
                    normalizedPath,
                    StringComparison.OrdinalIgnoreCase)
                && _statuses.TryRemove(pair.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }

    public TimeSpan GetRetryDelay(
        string scope,
        TimeSpan fallback,
        TimeSpan maximum)
    {
        var now = _clock();
        var next = _statuses.Values
            .Where(
                status =>
                    status.State == "degraded"
                    && string.Equals(
                        status.Scope,
                        scope,
                        StringComparison.OrdinalIgnoreCase))
            .Select(static status => status.NextRetryAt)
            .Where(static retryAt => retryAt is not null)
            .Min();
        var delay = next is null ? fallback : next.Value - now;
        if (delay < TimeSpan.FromMilliseconds(250))
        {
            delay = TimeSpan.FromMilliseconds(250);
        }

        return delay > maximum ? maximum : delay;
    }

    public void RecordFailure(
        string scope,
        string path,
        string operation,
        Exception exception)
    {
        var normalizedPath = NormalizePath(path);
        var now = _clock();
        var errorCode = Classify(exception);
        var key = CreateKey(scope, normalizedPath, operation);
        _statuses.AddOrUpdate(
            key,
            _ => CreateFailure(
                scope,
                normalizedPath,
                operation,
                errorCode,
                exception.GetType().Name,
                now,
                attempts: 1,
                consecutiveFailures: 1,
                firstFailureAt: now),
            (_, current) =>
            {
                var failures = current.ConsecutiveFailures + 1;
                return CreateFailure(
                    scope,
                    normalizedPath,
                    operation,
                    errorCode,
                    exception.GetType().Name,
                    now,
                    current.Attempts + 1,
                    failures,
                    current.FirstFailureAt ?? now) with
                {
                    LastSuccessAt = current.LastSuccessAt,
                    RecoveredAt = current.RecoveredAt
                };
            });
    }

    public void RecordSuccess(string scope, string path, string operation)
    {
        var normalizedPath = NormalizePath(path);
        var key = CreateKey(scope, normalizedPath, operation);
        if (!_statuses.TryGetValue(key, out _))
        {
            return;
        }

        var now = _clock();
        _statuses.AddOrUpdate(
            key,
            _ => throw new InvalidOperationException("A recovered status must already exist."),
            (_, current) => current with
            {
                State = "recovered",
                ErrorCode = null,
                Message = "The path became readable again without changing its ACL.",
                Attempts = current.Attempts + 1,
                ConsecutiveFailures = 0,
                LastAttemptAt = now,
                LastSuccessAt = now,
                NextRetryAt = null,
                RecoveredAt = now
            });
    }

    public static bool IsRecoverableSourceException(Exception exception)
    {
        return exception is UnauthorizedAccessException
            or IOException
            or SecurityException;
    }

    private SourcePathStatus CreateFailure(
        string scope,
        string path,
        string operation,
        string errorCode,
        string exceptionType,
        DateTimeOffset now,
        int attempts,
        int consecutiveFailures,
        DateTimeOffset firstFailureAt)
    {
        var exponent = Math.Min(6, Math.Max(0, consecutiveFailures - 1));
        var retryTicks = Math.Min(
            _maximumRetryDelay.Ticks,
            _baseRetryDelay.Ticks * (1L << exponent));
        var retryDelay = TimeSpan.FromTicks(retryTicks);
        return new SourcePathStatus(
            scope,
            path,
            operation,
            "degraded",
            errorCode,
            $"{exceptionType} while attempting {operation}; sibling paths remain eligible.",
            attempts,
            consecutiveFailures,
            now,
            firstFailureAt,
            null,
            now + retryDelay,
            null);
    }

    private static string Classify(Exception exception)
    {
        return exception switch
        {
            UnauthorizedAccessException or SecurityException => "access_denied",
            DirectoryNotFoundException or FileNotFoundException => "not_found",
            PathTooLongException => "path_too_long",
            IOException when IsDiskFull(exception.HResult) => "disk_full",
            IOException => "io_error",
            _ => "unknown"
        };
    }

    private static bool IsDiskFull(int hresult)
    {
        var code = hresult & 0xFFFF;
        return code is 0x27 or 0x70;
    }

    private static string CreateKey(string scope, string path, string operation)
    {
        return $"{scope}\n{operation}\n{path}";
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            return path;
        }
    }
}

public interface ISourceTreeAccess
{
    IReadOnlyList<string> GetFiles(string directory, string searchPattern);

    IReadOnlyList<string> GetDirectories(string directory);

    FileAttributes GetAttributes(string path);

    FileInfo GetFileInfo(string path);
}

public sealed class PhysicalSourceTreeAccess : ISourceTreeAccess
{
    public IReadOnlyList<string> GetFiles(string directory, string searchPattern)
    {
        return Directory.GetFiles(directory, searchPattern, SearchOption.TopDirectoryOnly);
    }

    public IReadOnlyList<string> GetDirectories(string directory)
    {
        return Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly);
    }

    internal static (List<FileInfo> Files, List<string> Directories) GetRolloutEntries(
        string directory, string searchPattern)
    {
        // Match Directory.GetFiles(..., SearchOption.TopDirectoryOnly), including
        // hidden entries. The listed lengths and times can lag an open writer: the
        // scan below confirms each file against its live values.
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
        var expression = FileSystemName.TranslateWin32Expression(searchPattern);
        var files = new List<FileInfo>();
        var directories = new List<string>();
        var entries = new FileSystemEnumerable<(string? Directory, FileInfo? File)>(
            directory, static (ref FileSystemEntry e) => e.IsDirectory
                ? (e.ToSpecifiedFullPath(), null) : (null, (FileInfo)e.ToFileSystemInfo()), options);
        foreach (var (child, file) in entries)
        {
            if (child is not null) directories.Add(child);
            else if (FileSystemName.MatchesWin32Expression(expression, file!.Name, OperatingSystem.IsWindows()))
                files.Add(file);
        }
        return (files, directories);
    }

    public FileAttributes GetAttributes(string path)
    {
        return File.GetAttributes(path);
    }

    public FileInfo GetFileInfo(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        return Readable(info);
    }

    /// <summary>The listed file with its live metadata; fails exactly where <see cref="GetFileInfo"/> would.</summary>
    internal static FileInfo Confirm(FileInfo listed)
    {
        listed.RefreshLive();
        return Readable(listed);
    }

    private static FileInfo Readable(FileInfo info)
    {
        _ = info.Length;
        _ = info.LastWriteTimeUtc;
        return info;
    }
}

public sealed record SafeSourceTreeScanResult(
    IReadOnlyList<FileInfo> Files,
    int DirectoriesVisited,
    int Failures,
    int SkippedReparsePoints);

public sealed class SafeSourceTreeScanner
{
    private readonly SourcePathStatusRegistry _statuses;
    private readonly ISourceTreeAccess _access;

    public SafeSourceTreeScanner(
        SourcePathStatusRegistry statuses,
        ISourceTreeAccess? access = null)
    {
        _statuses = statuses;
        _access = access ?? new PhysicalSourceTreeAccess();
    }

    public SafeSourceTreeScanResult Scan(
        string root,
        string searchPattern,
        string scope,
        CancellationToken cancellationToken = default,
        Func<string, bool>? includeFile = null)
    {
        var files = new List<FileInfo>();
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        var visited = 0;
        var failures = 0;
        var skippedReparsePoints = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            visited++;

            IEnumerable<(string Path, FileInfo? Listed)> discoveredFiles;
            IReadOnlyList<string>? children = null;
            try
            {
                if (_access is PhysicalSourceTreeAccess && searchPattern is "*.jsonl" or "*.jsonl*")
                {
                    (var listed, children) = PhysicalSourceTreeAccess.GetRolloutEntries(directory, searchPattern);
                    discoveredFiles = listed.Select(static file => (file.FullName, (FileInfo?)file));
                }
                else
                    discoveredFiles = _access.GetFiles(directory, searchPattern)
                        .Select(static path => (path, (FileInfo?)null));
                _statuses.RecordSuccess(scope, directory, "enumerate_files");
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                failures++;
                _statuses.RecordFailure(scope, directory, "enumerate_files", exception);
                discoveredFiles = [];
            }

            foreach (var (path, listed) in discoveredFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (includeFile is not null && !includeFile(path))
                {
                    continue;
                }
                try
                {
                    files.Add(listed is null ? _access.GetFileInfo(path) : PhysicalSourceTreeAccess.Confirm(listed));
                    _statuses.RecordSuccess(scope, path, "read_metadata");
                }
                catch (Exception exception) when (
                    SourcePathStatusRegistry.IsRecoverableSourceException(exception))
                {
                    failures++;
                    _statuses.RecordFailure(scope, path, "read_metadata", exception);
                }
            }

            IReadOnlyList<string> discoveredDirectories;
            try
            {
                // If listing files failed, still attempt the directory half independently.
                discoveredDirectories = children ?? _access.GetDirectories(directory);
                _statuses.RecordSuccess(scope, directory, "enumerate_directories");
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                failures++;
                _statuses.RecordFailure(scope, directory, "enumerate_directories", exception);
                continue;
            }

            foreach (var child in discoveredDirectories
                         .OrderByDescending(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((_access.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        skippedReparsePoints++;
                        continue;
                    }

                    _statuses.RecordSuccess(scope, child, "read_attributes");
                    pending.Push(child);
                }
                catch (Exception exception) when (
                    SourcePathStatusRegistry.IsRecoverableSourceException(exception))
                {
                    failures++;
                    _statuses.RecordFailure(scope, child, "read_attributes", exception);
                }
            }
        }

        return new SafeSourceTreeScanResult(
            files,
            visited,
            failures,
            skippedReparsePoints);
    }
}
