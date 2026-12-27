using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Reliability;

public sealed record ClaudeAttributionWorkerStatus(
    bool Installed,
    bool Alive,
    int? WorkerProcessId,
    string? State,
    long? PendingDesktopRecords,
    long? Passes,
    long? SkippedUnchanged,
    DateTimeOffset? StatusAt,
    DateTimeOffset? LastPassAt,
    int RestartsThisHour,
    string? LastRestartError,
    string Summary);

/// <summary>
/// Supervises the Python Claude account attribution worker from inside the
/// service (CP1 D-10). The launcher still starts it; the service restarts it
/// when it died, at most three times per hour, and reports its state in the
/// diagnostics list. The worker's attribution rules are not changed here.
/// </summary>
public sealed class ClaudeAttributionWorkerSupervisor
{
    public const string StatusFileName = "claude-attribution-status.json";
    private const string StartLockFileName = ".claude-attribution-start.lock";
    private const int MaximumRestartsPerHour = 3;
    private static readonly TimeSpan StaleStatus = TimeSpan.FromMinutes(5);
    private readonly string _dataDirectory;
    private readonly string? _workerScript;
    private readonly string? _endpointFile;
    private readonly int _serverProcessId;
    private readonly Func<string?> _resolvePython;
    private readonly Queue<DateTimeOffset> _restarts = new();
    private string? _lastRestartError;

    public ClaudeAttributionWorkerSupervisor(
        string dataDirectory,
        string? installRoot,
        string? endpointFile,
        int serverProcessId,
        Func<string?>? resolvePython = null)
    {
        _dataDirectory = dataDirectory;
        var script = installRoot is null
            ? null
            : Path.Combine(installRoot, "claude-attribution", "claude_account_reconciler.py");
        _workerScript = script is not null && File.Exists(script) ? script : null;
        _endpointFile = endpointFile;
        _serverProcessId = serverProcessId;
        _resolvePython = resolvePython ?? FindPythonOnPath;
    }

    public ClaudeAttributionWorkerStatus Check(DateTimeOffset now, bool allowRestart)
    {
        var status = ReadStatus();
        var workerPid = status.WorkerPid;
        var alive = status.ServerPid == _serverProcessId
                    && workerPid is { } pid
                    && IsPythonProcessAlive(pid);
        while (_restarts.Count > 0 && now - _restarts.Peek() > TimeSpan.FromHours(1))
        {
            _restarts.Dequeue();
        }

        if (!alive && allowRestart && _workerScript is not null && _endpointFile is not null
            && _restarts.Count < MaximumRestartsPerHour)
        {
            var start = TryStartWorker();
            if (start.Attempted)
            {
                _restarts.Enqueue(now);
                _lastRestartError = start.Error;
            }
        }

        var summary = _workerScript is null
            ? "此安装没有 Claude 账户归属 worker（claude-attribution\\claude_account_reconciler.py），不做监管。"
            : alive
                ? $"Claude 账户归属 worker 正在运行（进程 {workerPid}）；待归属 Desktop 记录 {status.Pending?.ToString(CultureInfo.InvariantCulture) ?? "未知"}；"
                  + $"已执行 {status.Passes ?? 0} 轮，因输入未变化跳过 {status.SkippedUnchanged ?? 0} 轮；状态 {status.State ?? "未知"}。"
                : _restarts.Count >= MaximumRestartsPerHour
                    ? $"Claude 账户归属 worker 没有在运行，最近 1 小时已自动重启 {_restarts.Count} 次，暂停重启；最后一次错误：{_lastRestartError ?? "无"}。"
                    : _endpointFile is null
                        ? "Claude 账户归属 worker 没有在运行；本次服务不是由启动器拉起（缺少端点文件），不自动重启。"
                        : $"Claude 账户归属 worker 没有在运行，已尝试重新启动（最近 1 小时 {_restarts.Count} 次）{(_lastRestartError is null ? "" : "，错误：" + _lastRestartError)}。";
        return new ClaudeAttributionWorkerStatus(
            _workerScript is not null,
            alive,
            workerPid,
            status.State,
            status.Pending,
            status.Passes,
            status.SkippedUnchanged,
            status.At,
            status.LastPassAt,
            _restarts.Count,
            _lastRestartError,
            summary);
    }

    public SourceDiagnostic ToDiagnostic(ClaudeAttributionWorkerStatus status, DateTimeOffset now)
    {
        var stale = status.StatusAt is { } at && now - at > StaleStatus;
        var state = !status.Installed
            ? "healthy"
            : status.Alive && !stale
                ? "healthy"
                : "degraded";
        return new SourceDiagnostic(
            "claude-attribution-worker",
            "claude",
            state,
            status.Summary + (stale ? " 状态文件超过 5 分钟没有更新。" : string.Empty),
            now,
            status.Passes ?? 0,
            0,
            0,
            status.Alive ? 100 : 0,
            LastAttemptAt: status.LastPassAt,
            LastSuccessAt: status.Alive ? status.StatusAt : null,
            LastFailureCode: status.Alive ? null : status.LastRestartError is null ? "worker_not_running" : "worker_restart_failed");
    }

    private (int? ServerPid, int? WorkerPid, string? State, long? Pending, long? Passes, long? SkippedUnchanged, DateTimeOffset? At, DateTimeOffset? LastPassAt) ReadStatus()
    {
        try
        {
            var path = Path.Combine(_dataDirectory, StatusFileName);
            if (!File.Exists(path))
            {
                return default;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return (
                Int(root, "serverPid") is { } server ? (int)server : null,
                Int(root, "workerPid") is { } worker ? (int)worker : null,
                Str(root, "state"),
                Int(root, "pendingDesktopRecords"),
                Int(root, "passes"),
                Int(root, "skippedUnchanged"),
                Date(root, "at"),
                Date(root, "lastPassAt"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private (bool Attempted, string? Error) TryStartWorker()
    {
        try
        {
            // Share the launcher lease and its synchronous PID receipt. The
            // worker's status is published later, after reconciliation begins.
            using var lease = File.Open(
                Path.Combine(_dataDirectory, StartLockFileName),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            if (HasLiveLaunchReceipt(lease))
            {
                return (false, null);
            }

            var status = ReadStatus();
            if (status.ServerPid == _serverProcessId
                && status.WorkerPid is { } existingPid
                && IsPythonProcessAlive(existingPid))
            {
                return (false, null);
            }

            var python = _resolvePython();
            if (python is null)
            {
                return (true, "python_not_found");
            }

            var databasePath = Path.Combine(_dataDirectory, "claude-code.db");
            var start = new ProcessStartInfo(python)
            {
                WorkingDirectory = Path.GetDirectoryName(_workerScript!)!,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-B");
            start.ArgumentList.Add(_workerScript!);
            start.ArgumentList.Add(databasePath);
            start.ArgumentList.Add("--server-pid");
            start.ArgumentList.Add(_serverProcessId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--endpoint");
            start.ArgumentList.Add(_endpointFile!);
            using var process = Process.Start(start);
            if (process is null)
            {
                return (true, "start_returned_null");
            }

            lease.SetLength(0);
            lease.Position = 0;
            JsonSerializer.Serialize(lease, new
            {
                workerPid = process.Id,
                startedUtcTicks = process.StartTime.ToUniversalTime().Ticks,
            });
            lease.Flush();
            return (true, null);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            return (false, null);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (true, exception.GetType().Name);
        }
    }

    private static bool HasLiveLaunchReceipt(Stream lease)
    {
        if (lease.Length == 0)
        {
            return false;
        }

        try
        {
            using var receipt = JsonDocument.Parse(lease);
            var root = receipt.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && Int(root, "workerPid") is { } pid && pid is > 0 and <= int.MaxValue
                   && Int(root, "startedUtcTicks") is { } started
                   && IsPythonProcessAlive((int)pid, started);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsPythonProcessAlive(int processId, long? startedUtcTicks = null)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited
                   && process.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase)
                   && (startedUtcTicks is null || process.StartTime.ToUniversalTime().Ticks == startedUtcTicks);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string? FindPythonOnPath()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory, "python.exe");
                if (File.Exists(candidate)
                    && !candidate.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }

    private static long? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Date(JsonElement element, string name) =>
        Str(element, name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;
}
