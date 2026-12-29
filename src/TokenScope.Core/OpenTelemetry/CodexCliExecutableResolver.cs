using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using TokenScope.Core.IO;

namespace TokenScope.Core.OpenTelemetry;

public sealed class CodexCliResolverOptions
{
    public string? ExplicitFallbackPath { get; init; } =
        Environment.GetEnvironmentVariable("TOKENSCOPE_CODEX_CLI_PATH");

    public string LocalApplicationDataDirectory { get; init; } =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public string PathEnvironment { get; init; } =
        Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

    public bool DiscoverPathCandidates { get; init; }

    public bool DiscoverRunningProcesses { get; init; } = true;

    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan SuccessfulProbeCacheDuration { get; init; } =
        TimeSpan.FromMinutes(5);

    public bool ReuseVerifiedAppServerVersion { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal Func<Process, CancellationToken, Task>? ProbeProcessReadyAsync
    {
        get;
        init;
    }

    internal void Validate()
    {
        if (ProbeTimeout <= TimeSpan.Zero || ProbeTimeout > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(ProbeTimeout));
        }

        if (SuccessfulProbeCacheDuration < TimeSpan.Zero
            || SuccessfulProbeCacheDuration > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(nameof(SuccessfulProbeCacheDuration));
        }
    }
}

public sealed record CodexCliResolution(
    string State,
    string? ExecutablePath,
    string? Version,
    string? DiscoverySource,
    int RunningProcessCount,
    DateTimeOffset? OldestRunningProcessStartedAtUtc,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<string> FailureCodes);

/// <summary>
/// Resolves the launchable Codex CLI that belongs to the current desktop
/// installation. Store-packaged WindowsApps binaries are deliberately ignored:
/// they can be visible to PATH while remaining unlaunchable to desktop clients.
/// </summary>
public sealed partial class CodexCliExecutableResolver
{
    private const int MaximumProbeOutputCharacters = 4096;

    private readonly CodexCliResolverOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedResolution? _cached;

    public CodexCliExecutableResolver(CodexCliResolverOptions? options = null)
    {
        _options = options ?? new CodexCliResolverOptions();
        _options.Validate();
    }

    public async Task<CodexCliResolution> ResolveAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = _options.TimeProvider.GetUtcNow();
            var discovery = DiscoverCandidates(now);
            var candidateSignature = string.Join(
                "\n",
                discovery.Candidates.Select(
                    static candidate =>
                        $"{candidate.Source}|{candidate.Path}|{candidate.Length}|"
                        + candidate.LastWriteAtUtc.UtcTicks));
            var cached = _cached;
            if (cached is not null
                && cached.Resolution.CheckedAtUtc <= now
                && (cached.Generation is null
                    ? cached.ExpiresAtUtc >= now
                    : cached.ExpiresAtUtc > now
                        && SourceGeneration.TryRead(cached.Resolution.ExecutablePath!) == cached.Generation)
                && string.Equals(
                    cached.CandidateSignature,
                    candidateSignature,
                    StringComparison.Ordinal))
            {
                return cached.Resolution with
                {
                    RunningProcessCount = discovery.RunningProcessCount,
                    OldestRunningProcessStartedAtUtc =
                        discovery.OldestRunningProcessStartedAtUtc,
                    CheckedAtUtc = now,
                    FailureCodes = discovery.FailureCodes
                        .Concat(cached.ProbeFailureCodes)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray()
                };
            }

            var failures = new List<string>(discovery.FailureCodes);
            var probeFailures = new List<string>();
            foreach (var candidate in discovery.Candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // An explicit or PATH executable may be a launcher: its
                // target can change without replacing the launcher itself.
                var generation = _options.ReuseVerifiedAppServerVersion && probeFailures.Count == 0
                    && candidate.Source is "active_process" or "local_install"
                    && _options.SuccessfulProbeCacheDuration > TimeSpan.Zero
                    && _options.SuccessfulProbeCacheDuration < TimeSpan.FromHours(1)
                    ? SourceGeneration.TryRead(candidate.Path) : null;
                var probe = await ProbeAsync(candidate.Path, cancellationToken);
                if (probe.Version is not null)
                {
                    var resolution = new CodexCliResolution(
                        "ready",
                        candidate.Path,
                        probe.Version,
                        candidate.Source,
                        discovery.RunningProcessCount,
                        discovery.OldestRunningProcessStartedAtUtc,
                        now,
                        failures.Distinct(StringComparer.Ordinal).ToArray());
                    _cached = new CachedResolution(
                        candidateSignature,
                        now + _options.SuccessfulProbeCacheDuration,
                        resolution,
                        probeFailures.ToArray(),
                        generation.HasValue && SourceGeneration.TryRead(candidate.Path) == generation
                            ? generation : null);
                    return resolution;
                }

                var probeFailure = probe.FailureCode ?? "probe_failed";
                failures.Add(probeFailure);
                probeFailures.Add(probeFailure);
            }

            _cached = null;
            return new CodexCliResolution(
                "unavailable",
                null,
                null,
                null,
                discovery.RunningProcessCount,
                discovery.OldestRunningProcessStartedAtUtc,
                now,
                failures.Distinct(StringComparer.Ordinal).ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    // A successful one-shot RPC proves the same executable is still usable.
    // Only the CLI version can be renewed. Account and quota calls stay live.
    internal void ReportAppServerResult(CodexCliResolution resolution, bool success)
    {
        if (!_options.ReuseVerifiedAppServerVersion || !_gate.Wait(0)) return;
        try
        {
            if (_cached is not { Generation: { } generation } cached
                || cached.Resolution.ExecutablePath != resolution.ExecutablePath
                || cached.Resolution.Version != resolution.Version
                || cached.Resolution.CheckedAtUtc > resolution.CheckedAtUtc) return;
            var initial = cached.Resolution.CheckedAtUtc;
            var lifetime = _options.SuccessfulProbeCacheDuration;
            if (!success || SourceGeneration.TryRead(resolution.ExecutablePath!) != generation)
            {
                // A failure must not postpone the original re-probe.
                _cached = cached with { ExpiresAtUtc = initial + lifetime };
                return;
            }
            var limit = initial + TimeSpan.FromHours(1);
            // The five-minute idle poll starts its delay after the RPC
            // finishes. Leave room for dispatch without moving the hard cap.
            var renewed = _options.TimeProvider.GetUtcNow() + lifetime + TimeSpan.FromSeconds(30);
            _cached = cached with { ExpiresAtUtc = renewed < limit ? renewed : limit };
        }
        finally
        {
            _gate.Release();
        }
    }

    private CandidateDiscovery DiscoverCandidates(DateTimeOffset now)
    {
        var candidates = new List<CodexCliCandidate>();
        var failures = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        var activePaths = new Dictionary<string, DateTimeOffset?>(PathComparer);
        var runningProcessCount = 0;
        DateTimeOffset? oldestRunningProcessStartedAtUtc = null;
        var localAppData = NormalizePath(_options.LocalApplicationDataDirectory);

        AddCandidate(
            candidates,
            seen,
            _options.ExplicitFallbackPath,
            "explicit_fallback",
            failures);

        if (_options.DiscoverRunningProcesses)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName("codex");
            }
            catch
            {
                processes = [];
                failures.Add("process_enumeration_failed");
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    // Restart diagnostics describe every running Codex process,
                    // not only executables which are safe probe candidates.
                    runningProcessCount++;
                    DateTimeOffset? startedAtUtc = null;
                    try
                    {
                        var started =
                            new DateTimeOffset(process.StartTime.ToUniversalTime());
                        startedAtUtc = started;
                        if (started <= now
                            && (oldestRunningProcessStartedAtUtc is null
                                || started < oldestRunningProcessStartedAtUtc))
                        {
                            oldestRunningProcessStartedAtUtc = started;
                        }
                    }
                    catch
                    {
                        failures.Add("process_start_time_unavailable");
                    }

                    string? path = null;
                    try
                    {
                        path = process.MainModule?.FileName;
                    }
                    catch
                    {
                        failures.Add("process_path_unavailable");
                    }

                    if (path is null)
                    {
                        continue;
                    }

                    if (IsWindowsAppsPath(path))
                    {
                        failures.Add("windowsapps_candidate_skipped");
                        continue;
                    }

                    if (!IsPathWithin(path, localAppData))
                    {
                        continue;
                    }

                    if (!activePaths.TryGetValue(path, out var knownStart)
                        || knownStart is null
                        || (startedAtUtc is not null && startedAtUtc > knownStart))
                    {
                        activePaths[path] = startedAtUtc;
                    }
                }
            }

            foreach (var activePath in activePaths
                         .OrderByDescending(static item => item.Value)
                         .ThenBy(static item => item.Key, PathComparer))
            {
                AddCandidate(
                    candidates,
                    seen,
                    activePath.Key,
                    "active_process",
                    failures);
            }
        }

        var installRoot = Path.Combine(
            localAppData,
            "OpenAI",
            "Codex",
            "bin");
        try
        {
            if (Directory.Exists(installRoot))
            {
                foreach (var path in Directory
                             .EnumerateDirectories(installRoot)
                             .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? "codex.exe" : "codex"))
                             .Where(File.Exists)
                             .OrderByDescending(GetLastWriteAtUtcSafely))
                {
                    AddCandidate(
                        candidates,
                        seen,
                        path,
                        "local_install",
                        failures);
                }
            }
        }
        catch
        {
            failures.Add("local_install_scan_failed");
        }

        if (_options.DiscoverPathCandidates)
        {
            foreach (var directory in _options.PathEnvironment.Split(
                         Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries
                         | StringSplitOptions.TrimEntries))
            {
                AddCandidate(
                    candidates,
                    seen,
                    Path.Combine(
                        directory,
                        OperatingSystem.IsWindows() ? "codex.exe" : "codex"),
                    "path",
                    failures);
            }
        }

        return new CandidateDiscovery(
            candidates,
            runningProcessCount,
            oldestRunningProcessStartedAtUtc,
            failures.Distinct(StringComparer.Ordinal).ToArray());
    }

    private async Task<CodexCliProbe> ProbeAsync(
        string executablePath,
        CancellationToken cancellationToken)
    {
        Process? process = null;
        ProbeProcessJob? processJob = null;
        Task<string>? standardOutput = null;
        Task<string>? standardError = null;
        using var timeout = new CancellationTokenSource();
        if (_options.ProbeProcessReadyAsync is null)
        {
            timeout.CancelAfter(_options.ProbeTimeout);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        try
        {
            var startInfo = new ProcessStartInfo(executablePath, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            if (OperatingSystem.IsWindows())
            {
                processJob = ProbeProcessJob.TryCreate();
                if (processJob is null)
                {
                    return new CodexCliProbe(null, "probe_job_setup_failed");
                }
            }

            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return new CodexCliProbe(null, "probe_start_failed");
            }

            if (processJob is not null && !processJob.TryAssign(process))
            {
                TryTerminate(process);
                return new CodexCliProbe(null, "probe_job_assignment_failed");
            }

            standardOutput = DrainBoundedAsync(
                process.StandardOutput,
                linked.Token);
            standardError = DrainBoundedAsync(
                process.StandardError,
                linked.Token);
            if (_options.ProbeProcessReadyAsync is { } processReady)
            {
                await processReady(process, cancellationToken);
                timeout.CancelAfter(_options.ProbeTimeout);
            }

            try
            {
                await process.WaitForExitAsync(linked.Token);
                await Task.WhenAll(standardOutput, standardError)
                    .WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (
                timeout.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                TryTerminate(process);
                return new CodexCliProbe(null, "probe_timeout");
            }

            var output = standardOutput.Result;
            var error = standardError.Result;
            if (process.ExitCode != 0)
            {
                return new CodexCliProbe(null, "probe_nonzero_exit");
            }

            var match = VersionPattern().Match(output + "\n" + error);
            return match.Success
                ? new CodexCliProbe(match.Groups["version"].Value, null)
                : new CodexCliProbe(null, "probe_unrecognized_version");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (process is not null)
            {
                TryTerminate(process);
            }

            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return new CodexCliProbe(null, "probe_access_denied");
        }
        catch
        {
            return new CodexCliProbe(null, "probe_launch_failed");
        }
        finally
        {
            // Closing a kill-on-close Windows job terminates every descendant
            // that inherited membership, including children which kept the
            // redirected output handles after the probed CLI had already exited.
            processJob?.Dispose();
            process?.Dispose();
            ObserveReadFailure(standardOutput);
            ObserveReadFailure(standardError);
        }
    }

    private static async Task<string> DrainBoundedAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var retained = new StringBuilder(MaximumProbeOutputCharacters);
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return retained.ToString();
            }

            var remaining = MaximumProbeOutputCharacters - retained.Length;
            if (remaining > 0)
            {
                retained.Append(buffer, 0, Math.Min(remaining, read));
            }
        }
    }

    private static void ObserveReadFailure(Task<string>? readTask)
    {
        if (readTask is null)
        {
            return;
        }

        _ = readTask.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously
            | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The process may have exited or become inaccessible between checks.
            // Cleanup must never extend the probe deadline or retain the gate.
        }
    }

    private static void AddCandidate(
        ICollection<CodexCliCandidate> candidates,
        ISet<string> seen,
        string? candidatePath,
        string source,
        ICollection<string> failures)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return;
        }

        string path;
        try
        {
            path = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return;
        }

        if (IsWindowsAppsPath(path))
        {
            failures.Add("windowsapps_candidate_skipped");
            return;
        }

        long length;
        DateTimeOffset lastWriteAtUtc;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                return;
            }

            var info = new FileInfo(path);
            length = info.Length;
            lastWriteAtUtc = info.LastWriteTimeUtc;
        }
        catch (UnauthorizedAccessException)
        {
            failures.Add("candidate_access_denied");
            return;
        }
        catch (System.Security.SecurityException)
        {
            failures.Add("candidate_access_denied");
            return;
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (!seen.Add(path))
        {
            return;
        }

        candidates.Add(new CodexCliCandidate(path, source, length, lastWriteAtUtc));
    }

    private static bool IsWindowsAppsPath(string path)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return true;
        }

        var segments = normalized.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(
            static segment => string.Equals(
                segment,
                "WindowsApps",
                StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPathWithin(string path, string directory)
    {
        try
        {
            var normalizedPath = Path.GetFullPath(path);
            var normalizedDirectory = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return normalizedPath.StartsWith(normalizedDirectory, PathComparison);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Path.GetTempPath();
        }

        return Path.GetFullPath(path);
    }

    private static DateTimeOffset GetLastWriteAtUtcSafely(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    [GeneratedRegex(
        @"(?im)^\s*codex(?:-cli)?\s+(?<version>[0-9A-Za-z][0-9A-Za-z.+_-]*)\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    private sealed class ProbeProcessJob : IDisposable
    {
        private const uint KillOnJobClose = 0x00002000;
        private const int ExtendedLimitInformationClass = 9;

        private readonly SafeFileHandle _handle;

        private ProbeProcessJob(SafeFileHandle handle)
        {
            _handle = handle;
        }

        public static ProbeProcessJob? TryCreate()
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            var information = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = KillOnJobClose
                }
            };
            if (!SetInformationJobObject(
                    handle,
                    ExtendedLimitInformationClass,
                    ref information,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                handle.Dispose();
                return null;
            }

            return new ProbeProcessJob(handle);
        }

        public bool TryAssign(Process process)
        {
            try
            {
                return AssignProcessToJobObject(_handle, process.SafeHandle);
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            _handle.Dispose();
        }

        [DllImport(
            "kernel32.dll",
            CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(
            IntPtr jobAttributes,
            string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            SafeFileHandle job,
            int informationClass,
            ref JobObjectExtendedLimitInformation information,
            uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(
            SafeFileHandle job,
            SafeHandle process);

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }

    private sealed record CodexCliCandidate(
        string Path,
        string Source,
        long Length,
        DateTimeOffset LastWriteAtUtc);

    private sealed record CandidateDiscovery(
        IReadOnlyList<CodexCliCandidate> Candidates,
        int RunningProcessCount,
        DateTimeOffset? OldestRunningProcessStartedAtUtc,
        IReadOnlyList<string> FailureCodes);

    private sealed record CodexCliProbe(string? Version, string? FailureCode);

    private sealed record CachedResolution(
        string CandidateSignature,
        DateTimeOffset ExpiresAtUtc,
        CodexCliResolution Resolution,
        IReadOnlyList<string> ProbeFailureCodes,
        SourceGeneration? Generation);
}
