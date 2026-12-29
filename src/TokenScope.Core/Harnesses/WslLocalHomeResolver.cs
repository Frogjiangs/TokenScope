using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace TokenScope.Core.Harnesses;

/// <summary>
/// Metadata read from <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss</c> for a registered WSL distribution.
/// </summary>
public sealed record WslRegistryDistribution(
    string DistroName,
    string? BasePath = null,
    int DefaultUid = 1000,
    int? State = null,
    bool IsDefault = false);

/// <summary>
/// Read-only abstraction over the Windows WSL Lxss registry hive so Linux unit tests can inject deterministic fixtures.
/// </summary>
public interface IWslRegistrySource
{
    IReadOnlyList<WslRegistryDistribution> ReadDistributions();
}

/// <summary>
/// Registry-first, process-free local WSL2 distribution home resolver and strict local loopback UNC allowlist.
/// <para>
/// Architectural guarantees:
/// <list type="bullet">
///   <item><description>Never launches any WSL CLI executable or child process.</description></item>
///   <item><description>Admits only registered non-Docker distros under <c>\\wsl.localhost\&lt;Distro&gt;\home\&lt;user&gt;\...</c> (and canonicalizes <c>\\wsl$\...</c>).</description></item>
///   <item><description>Rejects SMB/IP UNC paths, unregistered distros, <c>docker-desktop*</c>, <c>State==0</c>, <c>/etc</c>, <c>/mnt</c>, traversal (<c>.</c>/<c>..</c>), ADS (<c>:</c>), and control characters.</description></item>
///   <item><description>Enforces bounded 150ms reachability probes, 5-minute failure backoff, and in-flight deduplication per distro.</description></item>
/// </list>
/// </para>
/// </summary>
public sealed class WslLocalHomeResolver
{
    public const string RegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Lxss";
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan DefaultFailureBackoff = TimeSpan.FromMinutes(5);

    private const int MaxDistroNameLength = 128;
    private const int MaxPasswdBytes = 64 * 1024;
    private static readonly TimeSpan SuccessRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly char[] PathSeparators = ['\\', '/'];
    private static readonly IReadOnlyDictionary<string, string> EmptyStringMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static WslLocalHomeResolver Shared { get; } = new();

    private readonly IWslRegistrySource _registrySource;
    private readonly Func<string, CancellationToken, ValueTask<bool>> _reachabilityProbe;
    private readonly Func<string, int, CancellationToken, ValueTask<string?>> _homePathResolver;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<long> _monotonicMilliseconds;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _failureBackoff;

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _inFlightGate = new();
    private readonly Dictionary<string, InFlightWork<bool>> _inFlightProbes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InFlightWork<string?>> _inFlightHomeResolves = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DistroProbeState> _distroStates = new(StringComparer.OrdinalIgnoreCase);
    private long _inFlightSequence;
    private long _lastRefreshMonotonicMs;

    private IReadOnlyDictionary<string, string> _registeredDistros = EmptyStringMap;
    private WslDistroHome[] _reachableHomes = Array.Empty<WslDistroHome>();
    private IReadOnlyDictionary<string, string> _lastErrorCodes = EmptyStringMap;

    public WslLocalHomeResolver(
        IWslRegistrySource? registrySource = null,
        Func<string, CancellationToken, ValueTask<bool>>? reachabilityProbe = null,
        Func<string, int, CancellationToken, ValueTask<string?>>? homePathResolver = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? failureBackoff = null,
        Func<long>? monotonicMilliseconds = null)
    {
        if (probeTimeout is { } customTimeout && customTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(probeTimeout), "Probe timeout must be positive.");
        }

        if (failureBackoff is { } customBackoff && customBackoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(failureBackoff), "Failure backoff must be non-negative.");
        }

        _registrySource = registrySource ?? new WindowsWslRegistrySource();
        _reachabilityProbe = reachabilityProbe ?? DefaultReachabilityProbeAsync;
        _homePathResolver = homePathResolver ?? DefaultResolveHomeUserAsync;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _probeTimeout = probeTimeout ?? DefaultProbeTimeout;
        _failureBackoff = failureBackoff ?? DefaultFailureBackoff;
        _monotonicMilliseconds = monotonicMilliseconds ?? (static () => Environment.TickCount64);

        var (initialDistros, registryError) = ReadRegistrySnapshot();
        PublishRegisteredDistros(initialDistros);
        if (registryError is not null)
        {
            Volatile.Write(
                ref _lastErrorCodes,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["registry"] = registryError
                });
        }
    }

    public IReadOnlyList<WslDistroHome> ReachableHomes => Volatile.Read(ref _reachableHomes);

    public IReadOnlyDictionary<string, string> LastErrorCodes => Volatile.Read(ref _lastErrorCodes);

    public TimeSpan ProbeTimeout => _probeTimeout;

    public TimeSpan FailureBackoff => _failureBackoff;

    internal long LastRefreshMonotonicMilliseconds => Volatile.Read(ref _lastRefreshMonotonicMs);

    public async Task RefreshAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        var effectiveNow = nowUtc == default ? _utcNow().ToUniversalTime() : nowUtc.ToUniversalTime();

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (distributions, registryError) = ReadRegistrySnapshot();
            PublishRegisteredDistros(distributions);

            var activeNames = new HashSet<string>(
                distributions.Select(static d => d.DistroName),
                StringComparer.OrdinalIgnoreCase);

            var staleKeys = _distroStates.Keys.Where(key => !activeNames.Contains(key)).ToArray();
            foreach (var staleKey in staleKeys)
            {
                _distroStates.Remove(staleKey);
            }

            var reachableHomes = new List<WslDistroHome>();
            var errorCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (registryError is not null)
            {
                errorCodes["registry"] = registryError;
            }

            foreach (var distribution in distributions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var distro = distribution.DistroName;

                if (distribution.State == 0)
                {
                    errorCodes[distro] = "wsl_stopped";
                    _distroStates.Remove(distro);
                    continue;
                }

                if (_distroStates.TryGetValue(distro, out var cached) && effectiveNow < cached.NextProbeAtUtc)
                {
                    if (cached.Home is not null)
                    {
                        reachableHomes.Add(cached.Home);
                    }
                    else if (cached.ErrorCode is not null)
                    {
                        errorCodes[distro] = cached.ErrorCode;
                    }

                    continue;
                }

                var reachable = await ProbeReachabilityBoundedAsync(distro, cancellationToken).ConfigureAwait(false);
                if (!reachable)
                {
                    errorCodes[distro] = "wsl_stopped";
                    _distroStates[distro] = new DistroProbeState(
                        Home: null,
                        ErrorCode: "wsl_stopped",
                        NextProbeAtUtc: effectiveNow + _failureBackoff);
                    continue;
                }

                var rawHome = await ResolveHomeBoundedAsync(distro, distribution.DefaultUid, cancellationToken)
                    .ConfigureAwait(false);
                var normalizedHome = NormalizeResolvedHomePath(distro, rawHome);
                if (normalizedHome is null)
                {
                    errorCodes[distro] = "wsl_home_unresolved";
                    _distroStates[distro] = new DistroProbeState(
                        Home: null,
                        ErrorCode: "wsl_home_unresolved",
                        NextProbeAtUtc: effectiveNow + _failureBackoff);
                    continue;
                }

                var home = new WslDistroHome(distro, normalizedHome, IsReachable: true);
                reachableHomes.Add(home);
                _distroStates[distro] = new DistroProbeState(
                    Home: home,
                    ErrorCode: null,
                    NextProbeAtUtc: effectiveNow + SuccessRefreshInterval);
            }

            Volatile.Write(ref _reachableHomes, reachableHomes.ToArray());
            Volatile.Write(ref _lastErrorCodes, errorCodes);
            Volatile.Write(ref _lastRefreshMonotonicMs, _monotonicMilliseconds());
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public bool IsVerifiedWslLocalPath(string? path) =>
        TryNormalizeVerifiedLocalPath(path, out _);

    public bool TryNormalizeVerifiedLocalPath(string? path, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (!TryParseWslLocalPath(path, out var distroName, out var relativePath, out _))
        {
            return false;
        }

        var registered = Volatile.Read(ref _registeredDistros);
        if (!registered.TryGetValue(distroName, out var canonicalDistro))
        {
            return false;
        }

        normalizedPath = $@"\\wsl.localhost\{canonicalDistro}\{relativePath}";
        return true;
    }

    /// <summary>
    /// Pure cross-platform string parser for local WSL loopback UNC paths.
    /// Accepts only <c>\\wsl.localhost\&lt;Distro&gt;\home\&lt;user&gt;[\...]</c> and <c>\\wsl$\...</c>
    /// (with equivalent forward-slash separators) and normalizes output to <c>\\wsl.localhost\...</c>.
    /// </summary>
    public static bool TryParseWslLocalPath(
        string? path,
        out string distroName,
        out string relativePath,
        out string normalizedPath)
    {
        distroName = string.Empty;
        relativePath = string.Empty;
        normalizedPath = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (var ch in path)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        var text = path.Trim();
        if (text.Length < 4)
        {
            return false;
        }

        var backslashPrefix = text[0] == '\\' && text[1] == '\\';
        var forwardSlashPrefix = text[0] == '/' && text[1] == '/';
        if (!backslashPrefix && !forwardSlashPrefix)
        {
            return false;
        }

        var remainder = text[2..];
        if (remainder.Length == 0 || remainder[0] == '\\' || remainder[0] == '/')
        {
            return false;
        }

        // Allow one trailing separator on directory inputs; double trailing separators stay empty and fail.
        if (remainder[^1] == '\\' || remainder[^1] == '/')
        {
            remainder = remainder[..^1];
            if (remainder.Length == 0)
            {
                return false;
            }
        }

        var segments = remainder.Split(PathSeparators);
        if (segments.Length < 4)
        {
            return false;
        }

        var host = segments[0];
        if (!string.Equals(host, "wsl.localhost", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(host, "wsl$", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var distro = segments[1];
        if (!IsValidDistroName(distro) || IsExcludedDistroName(distro))
        {
            return false;
        }

        if (!string.Equals(segments[2], "home", StringComparison.Ordinal))
        {
            return false;
        }

        for (var index = 2; index < segments.Length; index++)
        {
            if (!IsValidRelativeSegment(segments[index]))
            {
                return false;
            }
        }

        distroName = distro;
        relativePath = string.Join('\\', segments, 2, segments.Length - 2);
        normalizedPath = $@"\\wsl.localhost\{distro}\{relativePath}";
        return true;
    }

    public static string CombinePath(string root, params string[] segments)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Root path must not be empty.", nameof(root));
        }

        var trimmedRoot = root.Trim();
        if (IsWindowsStylePath(trimmedRoot))
        {
            var normalizedRoot = trimmedRoot.StartsWith("//", StringComparison.Ordinal)
                ? "\\\\" + trimmedRoot[2..].Replace('/', '\\')
                : trimmedRoot.Replace('/', '\\');
            normalizedRoot = normalizedRoot.TrimEnd('\\');

            if (segments is null || segments.Length == 0)
            {
                return normalizedRoot.Length == 2 && normalizedRoot[1] == ':'
                    ? normalizedRoot + "\\"
                    : normalizedRoot;
            }

            var builder = new StringBuilder(normalizedRoot);
            var appendedAny = false;
            foreach (var rawSegment in segments)
            {
                if (string.IsNullOrWhiteSpace(rawSegment))
                {
                    continue;
                }

                var parts = rawSegment.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    builder.Append('\\');
                    builder.Append(part);
                    appendedAny = true;
                }
            }

            if (!appendedAny && normalizedRoot.Length == 2 && normalizedRoot[1] == ':')
            {
                builder.Append('\\');
            }

            return builder.ToString();
        }

        if (segments is null || segments.Length == 0)
        {
            return trimmedRoot;
        }

        var current = trimmedRoot;
        foreach (var rawSegment in segments)
        {
            if (string.IsNullOrWhiteSpace(rawSegment))
            {
                continue;
            }

            var parts = rawSegment.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
            }
        }

        return current;
    }

    public static string CombineHomePath(string homePath, params string[] segments) =>
        CombinePath(homePath, segments);

    internal static string? ParseEtcPasswdForHomeUser(string content, int defaultUid)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var lines = content.Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var fields = line.Split(':');
            if (fields.Length < 7)
            {
                continue;
            }

            if (!int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)
                || uid != defaultUid)
            {
                continue;
            }

            var shell = fields[6].Trim();
            if (shell.EndsWith("/nologin", StringComparison.OrdinalIgnoreCase)
                || shell.EndsWith("/false", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var homeField = fields[5].Trim().TrimEnd('/');
            if (homeField.StartsWith("/home/", StringComparison.Ordinal))
            {
                var candidateUser = homeField["/home/".Length..];
                if (IsValidRelativeSegment(candidateUser))
                {
                    return candidateUser;
                }
            }
        }

        return null;
    }

    private (IReadOnlyList<WslRegistryDistribution> Distributions, string? RegistryError) ReadRegistrySnapshot()
    {
        IReadOnlyList<WslRegistryDistribution>? raw;
        string? registryError = null;
        try
        {
            raw = _registrySource.ReadDistributions();
            if (_registrySource is WindowsWslRegistrySource windowsSource)
            {
                registryError = windowsSource.LastErrorCode;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return (Array.Empty<WslRegistryDistribution>(), "registry_unavailable");
        }

        if (raw is null || raw.Count == 0)
        {
            return (Array.Empty<WslRegistryDistribution>(), registryError);
        }

        var filtered = new List<WslRegistryDistribution>(raw.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in raw)
        {
            if (entry is null)
            {
                continue;
            }

            var trimmedName = entry.DistroName?.Trim();
            if (!IsValidDistroName(trimmedName) || IsExcludedDistroName(trimmedName))
            {
                continue;
            }

            if (!seen.Add(trimmedName))
            {
                continue;
            }

            filtered.Add(entry with { DistroName = trimmedName });
        }

        return (filtered, registryError);
    }

    private void PublishRegisteredDistros(IReadOnlyList<WslRegistryDistribution> distributions)
    {
        if (distributions.Count == 0)
        {
            Volatile.Write(ref _registeredDistros, EmptyStringMap);
            return;
        }

        var map = new Dictionary<string, string>(distributions.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var distribution in distributions)
        {
            if (distribution.State == 0)
            {
                continue;
            }

            map[distribution.DistroName] = distribution.DistroName;
        }

        Volatile.Write(ref _registeredDistros, map);
    }

    private async Task<bool> ProbeReachabilityBoundedAsync(string distroName, CancellationToken cancellationToken)
    {
        Task<bool> workTask;
        CancellationTokenSource? ownedCts = null;
        TaskCompletionSource<bool>? ownedTcs = null;
        long entryId = 0;
        var startedNew = false;

        lock (_inFlightGate)
        {
            if (_inFlightProbes.TryGetValue(distroName, out var existing) && !existing.Task.IsCompleted)
            {
                workTask = existing.Task;
            }
            else
            {
                ownedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ownedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                entryId = Interlocked.Increment(ref _inFlightSequence);
                _inFlightProbes[distroName] = new InFlightWork<bool>(entryId, ownedTcs.Task);
                workTask = ownedTcs.Task;
                startedNew = true;
            }
        }

        if (startedNew)
        {
            _ = ExecuteInFlightAsync(
                _inFlightProbes,
                distroName,
                entryId,
                ownedCts!,
                ownedTcs!,
                ct => _reachabilityProbe(distroName, ct),
                fallbackValue: false);
        }

        try
        {
            return await workTask.WaitAsync(_probeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (startedNew && ownedCts is not null)
            {
                try { ownedCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<string?> ResolveHomeBoundedAsync(
        string distroName,
        int defaultUid,
        CancellationToken cancellationToken)
    {
        Task<string?> workTask;
        CancellationTokenSource? ownedCts = null;
        TaskCompletionSource<string?>? ownedTcs = null;
        long entryId = 0;
        var startedNew = false;

        lock (_inFlightGate)
        {
            if (_inFlightHomeResolves.TryGetValue(distroName, out var existing) && !existing.Task.IsCompleted)
            {
                workTask = existing.Task;
            }
            else
            {
                ownedTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                ownedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                entryId = Interlocked.Increment(ref _inFlightSequence);
                _inFlightHomeResolves[distroName] = new InFlightWork<string?>(entryId, ownedTcs.Task);
                workTask = ownedTcs.Task;
                startedNew = true;
            }
        }

        if (startedNew)
        {
            _ = ExecuteInFlightAsync(
                _inFlightHomeResolves,
                distroName,
                entryId,
                ownedCts!,
                ownedTcs!,
                ct => _homePathResolver(distroName, defaultUid, ct),
                fallbackValue: null);
        }

        try
        {
            return await workTask.WaitAsync(_probeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (startedNew && ownedCts is not null)
            {
                try { ownedCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task ExecuteInFlightAsync<TResult>(
        Dictionary<string, InFlightWork<TResult>> table,
        string distroName,
        long entryId,
        CancellationTokenSource ownedCts,
        TaskCompletionSource<TResult> tcs,
        Func<CancellationToken, ValueTask<TResult>> operation,
        TResult fallbackValue)
    {
        try
        {
            var result = await operation(ownedCts.Token).ConfigureAwait(false);
            tcs.TrySetResult(result);
        }
        catch (Exception)
        {
            // Bounded best-effort probe never faults unobserved tasks.
            tcs.TrySetResult(fallbackValue);
        }
        finally
        {
            lock (_inFlightGate)
            {
                if (table.TryGetValue(distroName, out var current) && current.Id == entryId)
                {
                    table.Remove(distroName);
                }
            }

            ownedCts.Dispose();
        }
    }

    private static string? NormalizeResolvedHomePath(string canonicalDistro, string? resolved)
    {
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return null;
        }

        foreach (var ch in resolved)
        {
            if (char.IsControl(ch))
            {
                return null;
            }
        }

        var trimmed = resolved.Trim();

        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            if (!TryParseWslLocalPath(trimmed, out var parsedDistro, out var relativePath, out _)
                || !string.Equals(parsedDistro, canonicalDistro, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return $@"\\wsl.localhost\{canonicalDistro}\{relativePath}";
        }

        if (trimmed.StartsWith("/home/", StringComparison.Ordinal))
        {
            var userPart = trimmed["/home/".Length..].TrimEnd('/');
            return IsValidRelativeSegment(userPart)
                ? CombinePath($@"\\wsl.localhost\{canonicalDistro}", "home", userPart)
                : null;
        }

        return IsValidRelativeSegment(trimmed)
            ? CombinePath($@"\\wsl.localhost\{canonicalDistro}", "home", trimmed)
            : null;
    }

    private static ValueTask<bool> DefaultReachabilityProbeAsync(string distroName, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ValueTask.FromResult(false);
        }

        var rootPath = $@"\\wsl.localhost\{distroName}\";
        return new ValueTask<bool>(Task.Run(() => Directory.Exists(rootPath), cancellationToken));
    }

    private static ValueTask<string?> DefaultResolveHomeUserAsync(
        string distroName,
        int defaultUid,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ValueTask.FromResult<string?>(null);
        }

        var passwdPath = $@"\\wsl.localhost\{distroName}\etc\passwd";
        return new ValueTask<string?>(Task.Run(() => ReadPasswdUser(passwdPath, defaultUid), cancellationToken));
    }

    private static string? ReadPasswdUser(string passwdPath, int defaultUid)
    {
        try
        {
            using var stream = new FileStream(
                passwdPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxPasswdBytes];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var bytesRead = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (bytesRead <= 0)
                {
                    break;
                }

                totalRead += bytesRead;
            }

            if (totalRead == 0)
            {
                return null;
            }

            var content = Encoding.UTF8.GetString(buffer, 0, totalRead);
            return ParseEtcPasswdForHomeUser(content, defaultUid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static bool IsWindowsStylePath(string path) =>
        path.StartsWith("\\\\", StringComparison.Ordinal)
        || path.StartsWith("//", StringComparison.Ordinal)
        || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'));

    private static bool IsExcludedDistroName(string distroName) =>
        distroName.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidDistroName([NotNullWhen(true)] string? distroName)
    {
        if (string.IsNullOrWhiteSpace(distroName)
            || distroName.Length > MaxDistroNameLength
            || distroName.Trim().Length != distroName.Length
            || distroName is "." or "..")
        {
            return false;
        }

        foreach (var ch in distroName)
        {
            if (IsForbiddenSegmentChar(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidRelativeSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..")
        {
            return false;
        }

        foreach (var ch in segment)
        {
            if (IsForbiddenSegmentChar(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsForbiddenSegmentChar(char ch) =>
        char.IsControl(ch)
        || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|';

    private sealed record DistroProbeState(
        WslDistroHome? Home,
        string? ErrorCode,
        DateTimeOffset NextProbeAtUtc);

    private sealed record InFlightWork<TResult>(long Id, Task<TResult> Task);
}

internal sealed class EmptyWslRegistrySource : IWslRegistrySource
{
    public static EmptyWslRegistrySource Instance { get; } = new();

    public IReadOnlyList<WslRegistryDistribution> ReadDistributions() =>
        Array.Empty<WslRegistryDistribution>();
}

internal sealed class WindowsWslRegistrySource : IWslRegistrySource
{
    private string? _lastErrorCode;

    public string? LastErrorCode => Volatile.Read(ref _lastErrorCode);

    public IReadOnlyList<WslRegistryDistribution> ReadDistributions()
    {
        Volatile.Write(ref _lastErrorCode, null);
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<WslRegistryDistribution>();
        }

        return ReadWindowsDistributions();
    }

    [SupportedOSPlatform("windows")]
    private IReadOnlyList<WslRegistryDistribution> ReadWindowsDistributions()
    {
        var distributions = new List<WslRegistryDistribution>();
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(WslLocalHomeResolver.RegistrySubKey);
            if (lxss is null)
            {
                return distributions;
            }

            var defaultGuid = (lxss.GetValue("DefaultDistribution") as string)?.Trim();
            foreach (var subKeyName in lxss.GetSubKeyNames())
            {
                try
                {
                    using var subKey = lxss.OpenSubKey(subKeyName);
                    if (subKey is null)
                    {
                        continue;
                    }

                    var distroName = (subKey.GetValue("DistributionName") as string)?.Trim();
                    if (string.IsNullOrWhiteSpace(distroName))
                    {
                        continue;
                    }

                    var basePath = subKey.GetValue("BasePath") as string;
                    var defaultUid = ReadOptionalInt32(subKey.GetValue("DefaultUid")) ?? 1000;
                    var state = ReadOptionalInt32(subKey.GetValue("State"));
                    var isDefault = !string.IsNullOrWhiteSpace(defaultGuid)
                        && string.Equals(defaultGuid, subKeyName.Trim(), StringComparison.OrdinalIgnoreCase);

                    distributions.Add(new WslRegistryDistribution(
                        distroName,
                        basePath,
                        defaultUid,
                        state,
                        isDefault));
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
                {
                    Volatile.Write(ref _lastErrorCode, "registry_unavailable");
                }
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Volatile.Write(ref _lastErrorCode, "registry_unavailable");
        }

        return distributions;
    }

    private static int? ReadOptionalInt32(object? value) => value switch
    {
        int intValue => intValue,
        long longValue when longValue is >= int.MinValue and <= int.MaxValue => (int)longValue,
        uint uintValue when uintValue <= int.MaxValue => (int)uintValue,
        string text when int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };
}
