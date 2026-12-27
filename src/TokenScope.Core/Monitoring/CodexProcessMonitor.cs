using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TokenScope.Core.Monitoring;

public sealed record ProcessSnapshot(
    int ProcessId,
    string Name,
    double CpuPercent,
    long WorkingSetBytes,
    DateTimeOffset? StartedAt,
    bool Responding)
{
    public int? ParentProcessId { get; init; }

    public int TreeDepth { get; init; }

    public string ProcessRole { get; init; } = "codex-root";

    public string ClassificationReason { get; init; } = "legacy_name_match";

    public bool ClassificationTrusted { get; init; }

    public long PrivateMemoryBytes { get; init; }

    public int ThreadCount { get; init; }
}

public sealed record ProcessTreeClassification(
    int ProcessId,
    int RootProcessId,
    int TreeDepth,
    string ProcessRole,
    string ClassificationReason,
    bool ClassificationTrusted);

public sealed record ProcessOverview(
    DateTimeOffset ObservedAt,
    double TotalCpuPercent,
    long TotalWorkingSetBytes,
    IReadOnlyList<ProcessSnapshot> Processes)
{
    public long TotalPrivateMemoryBytes { get; init; }

    public int RootProcessCount { get; init; }

    public int DescendantProcessCount { get; init; }

    /// <summary>
    /// Number of processes classified into a trusted Codex tree before
    /// per-process counters were read. A process can exit or become unreadable
    /// between graph capture and sampling, so presentation code must not call
    /// the aggregate complete when this differs from SampledProcessCount.
    /// </summary>
    public int ClassifiedProcessCount { get; init; }

    public int SampledProcessCount { get; init; }

    public int SkippedProcessCount { get; init; }

    public bool SamplingComplete => SkippedProcessCount == 0;
}

public sealed class CodexProcessMonitor
{
    // Process.GetProcesses plus the Toolhelp parent snapshot is materially more
    // expensive than the token/quota reads. Keep process-tree telemetry responsive
    // without coupling a full system-process enumeration to every 1.5 s UI tick.
    private static readonly TimeSpan MinimumSampleInterval = TimeSpan.FromSeconds(5);

    private sealed record PreviousSample(TimeSpan CpuTime, DateTimeOffset ObservedAt);

    private readonly ConcurrentDictionary<int, PreviousSample> _previous = new();
    private readonly object _sampleGate = new();
    private ProcessOverview? _cached;
    private readonly bool _sampleHostProcesses;

    public CodexProcessMonitor() : this(sampleHostProcesses: true) { }

    public CodexProcessMonitor(bool sampleHostProcesses) => _sampleHostProcesses = sampleHostProcesses;

    public ProcessOverview Sample()
    {
        lock (_sampleGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_cached is not null && now - _cached.ObservedAt < MinimumSampleInterval)
            {
                return _cached;
            }

            _cached = _sampleHostProcesses ? SampleCore(now) : new(now, 0, 0, []);
            return _cached;
        }
    }

    private ProcessOverview SampleCore(DateTimeOffset observedAt)
    {
        var parentProcessIds = ReadParentProcessIds();
        var processes = Process.GetProcesses();
        var discovered = new Dictionary<int, ObservedProcess>();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    discovered[process.Id] = new ObservedProcess(
                        process,
                        process.ProcessName);
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException
                        or System.ComponentModel.Win32Exception)
                {
                }
            }

            var classifications = ClassifyProcessTree(
                discovered.ToDictionary(
                    static pair => pair.Key,
                    static pair => pair.Value.Name),
                parentProcessIds,
                discovered.Keys,
                FindTrustedCodexDesktopParents(
                    discovered,
                    parentProcessIds));
            return CreateOverview(
                observedAt,
                discovered,
                classifications,
                parentProcessIds);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private ProcessOverview CreateOverview(
        DateTimeOffset observedAt,
        IReadOnlyDictionary<int, ObservedProcess> discovered,
        IReadOnlyDictionary<int, ProcessTreeClassification> classifications,
        IReadOnlyDictionary<int, int> parentProcessIds)
    {
        var snapshots = new List<ProcessSnapshot>();
        foreach (var (processId, classification) in classifications)
        {
            if (!discovered.TryGetValue(processId, out var observed))
            {
                continue;
            }

            var process = observed.Process;
            try
            {
                var cpuTime = process.TotalProcessorTime;
                var cpuPercent = 0.0;
                if (_previous.TryGetValue(process.Id, out var previous))
                {
                    var elapsed = (observedAt - previous.ObservedAt).TotalMilliseconds;
                    var cpuElapsed = (cpuTime - previous.CpuTime).TotalMilliseconds;
                    if (elapsed > 0)
                    {
                        cpuPercent = Math.Clamp(
                            cpuElapsed / elapsed * 100.0 / Environment.ProcessorCount,
                            0,
                            100);
                    }
                }

                _previous[process.Id] = new PreviousSample(cpuTime, observedAt);
                DateTimeOffset? startedAt;
                try
                {
                    startedAt = process.StartTime;
                }
                catch (InvalidOperationException)
                {
                    startedAt = null;
                }

                snapshots.Add(
                    new ProcessSnapshot(
                        process.Id,
                        observed.Name,
                        Math.Round(cpuPercent, 2),
                        process.WorkingSet64,
                        startedAt,
                        process.Responding)
                    {
                        ParentProcessId = parentProcessIds.TryGetValue(
                            process.Id,
                            out var parentProcessId)
                                ? parentProcessId
                                : null,
                        TreeDepth = classification.TreeDepth,
                        ProcessRole = classification.ProcessRole,
                        ClassificationReason = classification.ClassificationReason,
                        ClassificationTrusted = classification.ClassificationTrusted,
                        PrivateMemoryBytes = Math.Max(
                            0,
                            process.PrivateMemorySize64),
                        ThreadCount = Math.Max(0, process.Threads.Count)
                    });
            }
            catch (Exception exception) when (
                exception is InvalidOperationException
                    or System.ComponentModel.Win32Exception
                    or NotSupportedException)
            {
            }
        }

        var liveIds = snapshots.Select(item => item.ProcessId).ToHashSet();
        foreach (var processId in _previous.Keys)
        {
            if (!liveIds.Contains(processId))
            {
                _previous.TryRemove(processId, out _);
            }
        }

        var ordered = snapshots
            .OrderBy(static item => item.TreeDepth)
            .ThenByDescending(static item => item.WorkingSetBytes)
            .ThenBy(static item => item.ProcessId)
            .ToArray();
        return new ProcessOverview(
            observedAt,
            Math.Round(snapshots.Sum(item => item.CpuPercent), 2),
            snapshots.Sum(item => item.WorkingSetBytes),
            ordered)
        {
            TotalPrivateMemoryBytes = snapshots.Sum(
                static item => item.PrivateMemoryBytes),
            RootProcessCount = snapshots.Count(
                static item => item.ProcessRole == "codex-root"),
            DescendantProcessCount = snapshots.Count(
                static item => item.ProcessRole == "descendant"),
            ClassifiedProcessCount = classifications.Count,
            SampledProcessCount = snapshots.Count,
            SkippedProcessCount = Math.Max(0, classifications.Count - snapshots.Count)
        };
    }

    /// <summary>
    /// Classifies a captured process graph without inspecting command lines.
    /// Nested Codex-name matches are descendants of the highest matched
    /// ancestor, so one operating-system process tree contributes one root.
    /// </summary>
    public static IReadOnlyDictionary<int, ProcessTreeClassification> ClassifyProcessTree(
        IReadOnlyDictionary<int, string> processNames,
        IReadOnlyDictionary<int, int> parentProcessIds,
        IEnumerable<int>? discoveredIds = null,
        IReadOnlySet<int>? trustedDesktopParentIds = null)
    {
        ArgumentNullException.ThrowIfNull(processNames);
        ArgumentNullException.ThrowIfNull(parentProcessIds);

        var discovered = (discoveredIds ?? processNames.Keys).ToHashSet();
        var candidates = processNames
            .Where(pair =>
                discovered.Contains(pair.Key)
                && IsTrustedCodexProcessName(pair.Value))
            .Select(static pair => pair.Key)
            .ToHashSet();
        var exactRoots = candidates
            .Where(candidate =>
                !HasCandidateAncestor(
                    candidate,
                    candidates,
                    parentProcessIds))
            .ToHashSet();
        var usedCycleFallback = exactRoots.Count == 0 && candidates.Count > 0;
        if (usedCycleFallback)
        {
            exactRoots.Add(candidates.Min());
        }

        trustedDesktopParentIds ??= new HashSet<int>();
        var roots = exactRoots
            .Select(exactRoot =>
                parentProcessIds.TryGetValue(exactRoot, out var parentId)
                && discovered.Contains(parentId)
                && trustedDesktopParentIds.Contains(parentId)
                    ? parentId
                    : exactRoot)
            .ToHashSet();

        var children = parentProcessIds
            .Where(pair => discovered.Contains(pair.Key))
            .GroupBy(static pair => pair.Value)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(pair => pair.Key).ToArray());
        var classified = new Dictionary<int, ProcessTreeClassification>();
        var pending = new Queue<(int ProcessId, int RootId, int Depth)>();
        foreach (var root in roots.Order())
        {
            if (classified.TryAdd(
                    root,
                    new ProcessTreeClassification(
                        root,
                        root,
                        0,
                        "codex-root",
                        usedCycleFallback
                            ? "parent_cycle_fallback"
                            : trustedDesktopParentIds.Contains(root)
                                ? "trusted_codex_desktop_direct_parent"
                                : "codex_name_match_without_codex_ancestor",
                        !usedCycleFallback)))
            {
                pending.Enqueue((root, root, 0));
            }
        }

        while (pending.TryDequeue(out var current))
        {
            if (!children.TryGetValue(current.ProcessId, out var childIds))
            {
                continue;
            }

            foreach (var childId in childIds)
            {
                var classification = new ProcessTreeClassification(
                    childId,
                    current.RootId,
                    current.Depth + 1,
                    "descendant",
                    candidates.Contains(childId)
                        ? "nested_codex_name_deduplicated_by_parent"
                        : "descendant_of_codex_root",
                    !usedCycleFallback);
                if (classified.TryAdd(childId, classification))
                {
                    pending.Enqueue((childId, current.RootId, current.Depth + 1));
                }
            }
        }

        return classified;
    }

    private static IReadOnlySet<int> FindTrustedCodexDesktopParents(
        IReadOnlyDictionary<int, ObservedProcess> discovered,
        IReadOnlyDictionary<int, int> parentProcessIds)
    {
        var result = new HashSet<int>();
        foreach (var (processId, child) in discovered)
        {
            if (!IsTrustedCodexProcessName(child.Name)
                || !parentProcessIds.TryGetValue(processId, out var parentId)
                || !discovered.TryGetValue(parentId, out var parent))
            {
                continue;
            }

            var parentEvidence = TryReadProcessIdentity(parent);
            var childEvidence = TryReadProcessIdentity(child);
            if (parentEvidence is not null
                && childEvidence is not null
                && IsTrustedCodexDesktopParentIdentity(
                    parentEvidence,
                    childEvidence))
            {
                result.Add(parentId);
            }
        }

        return result;
    }

    private static ProcessIdentityEvidence? TryReadProcessIdentity(
        ObservedProcess observed)
    {
        try
        {
            var path = observed.Process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var version = FileVersionInfo.GetVersionInfo(path);
            return new ProcessIdentityEvidence(
                observed.Name,
                path,
                version.CompanyName,
                version.ProductName,
                version.FileDescription,
                observed.Process.StartTime);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
                or System.ComponentModel.Win32Exception
                or NotSupportedException
                or IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static bool IsTrustedCodexDesktopParentIdentity(
        ProcessIdentityEvidence parent,
        ProcessIdentityEvidence child)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);
        if (!string.Equals(
                Path.GetFileNameWithoutExtension(parent.ProcessName.Trim()),
                "ChatGPT",
                StringComparison.OrdinalIgnoreCase)
            || !IsTrustedCodexProcessName(child.ProcessName)
            || !string.Equals(
                parent.CompanyName?.Trim(),
                "OpenAI OpCo, LLC",
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                parent.ProductName?.Trim(),
                "Codex",
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                parent.FileDescription?.Trim(),
                "Codex",
                StringComparison.OrdinalIgnoreCase)
            || parent.StartedAt > child.StartedAt)
        {
            return false;
        }

        return TryReadCodexPackagePath(
                   parent.ExecutablePath,
                   out var parentPackage,
                   out var parentRelative)
               && TryReadCodexPackagePath(
                   child.ExecutablePath,
                   out var childPackage,
                   out var childRelative)
               && string.Equals(
                   parentPackage,
                   childPackage,
                   StringComparison.OrdinalIgnoreCase)
               && string.Equals(
                   parentRelative,
                   @"app\ChatGPT.exe",
                   StringComparison.OrdinalIgnoreCase)
               && childRelative.StartsWith(
                   @"app\",
                   StringComparison.OrdinalIgnoreCase)
               && string.Equals(
                   Path.GetFileNameWithoutExtension(childRelative),
                   "codex",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadCodexPackagePath(
        string executablePath,
        out string packagePath,
        out string relativePath)
    {
        packagePath = string.Empty;
        relativePath = string.Empty;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(executablePath).Replace('/', '\\');
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            return false;
        }

        var programFiles = Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Replace('/', '\\');
        var windowsAppsPrefix = programFiles + @"\WindowsApps\";
        if (!fullPath.StartsWith(
                windowsAppsPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var packageStart = windowsAppsPrefix.Length;
        var packageEnd = fullPath.IndexOf('\\', packageStart);
        if (packageEnd <= packageStart)
        {
            return false;
        }

        var packageName = fullPath[packageStart..packageEnd];
        if (!packageName.StartsWith(
                "OpenAI.Codex_",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        packagePath = fullPath[..packageEnd];
        relativePath = fullPath[(packageEnd + 1)..];
        return relativePath.Length > 0;
    }

    private static bool IsTrustedCodexProcessName(string processName)
    {
        var normalized = Path.GetFileNameWithoutExtension(processName.Trim());
        return string.Equals(normalized, "codex", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCandidateAncestor(
        int processId,
        IReadOnlySet<int> candidates,
        IReadOnlyDictionary<int, int> parentProcessIds)
    {
        var visited = new HashSet<int> { processId };
        var current = processId;
        for (var depth = 0; depth < 64; depth++)
        {
            if (!parentProcessIds.TryGetValue(current, out var parent)
                || parent <= 0
                || !visited.Add(parent))
            {
                return false;
            }

            if (candidates.Contains(parent))
            {
                return true;
            }

            current = parent;
        }

        return false;
    }

    private static HashSet<int> ExpandDescendants(
        IReadOnlySet<int> rootIds,
        IReadOnlyDictionary<int, int> parentProcessIds,
        IEnumerable<int> discoveredIds)
    {
        var discovered = discoveredIds.ToHashSet();
        var children = parentProcessIds
            .Where(pair => discovered.Contains(pair.Key))
            .GroupBy(static pair => pair.Value)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(pair => pair.Key).ToArray());
        var included = rootIds.ToHashSet();
        var pending = new Queue<int>(rootIds);
        while (pending.TryDequeue(out var parentId))
        {
            if (!children.TryGetValue(parentId, out var childIds))
            {
                continue;
            }

            foreach (var childId in childIds)
            {
                if (included.Add(childId))
                {
                    pending.Enqueue(childId);
                }
            }
        }

        return included;
    }

    private static int GetTreeDepth(
        int processId,
        IReadOnlySet<int> rootIds,
        IReadOnlyDictionary<int, int> parentProcessIds)
    {
        if (rootIds.Contains(processId))
        {
            return 0;
        }

        var visited = new HashSet<int> { processId };
        var current = processId;
        for (var depth = 1; depth <= 64; depth++)
        {
            if (!parentProcessIds.TryGetValue(current, out var parent)
                || parent <= 0
                || !visited.Add(parent))
            {
                return depth;
            }

            if (rootIds.Contains(parent))
            {
                return depth;
            }

            current = parent;
        }

        return 64;
    }

    private static IReadOnlyDictionary<int, int> ReadParentProcessIds()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new Dictionary<int, int>();
        }

        var result = new Dictionary<int, int>();
        using var snapshot = NativeMethods.CreateToolhelp32Snapshot(
            NativeMethods.Th32CsSnapProcess,
            0);
        if (snapshot.IsInvalid)
        {
            return result;
        }

        var entry = new NativeMethods.ProcessEntry32
        {
            Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry32>()
        };
        if (!NativeMethods.Process32First(snapshot, ref entry))
        {
            return result;
        }

        do
        {
            if (entry.ProcessId > 0 && entry.ParentProcessId > 0)
            {
                result[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            }

            entry.Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry32>();
        }
        while (NativeMethods.Process32Next(snapshot, ref entry));

        return result;
    }

    private sealed record ObservedProcess(Process Process, string Name);

    internal sealed record ProcessIdentityEvidence(
        string ProcessName,
        string ExecutablePath,
        string? CompanyName,
        string? ProductName,
        string? FileDescription,
        DateTimeOffset StartedAt);

    private static class NativeMethods
    {
        public const uint Th32CsSnapProcess = 0x00000002;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeFileHandle CreateToolhelp32Snapshot(
            uint flags,
            uint processId);

        [DllImport(
            "kernel32.dll",
            CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Process32First(
            SafeFileHandle snapshot,
            ref ProcessEntry32 entry);

        [DllImport(
            "kernel32.dll",
            CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Process32Next(
            SafeFileHandle snapshot,
            ref ProcessEntry32 entry);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint ThreadCount;
            public uint ParentProcessId;
            public int BasePriority;
            public uint Flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string? ExecutableFile;
        }
    }
}
