using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Reliability;

/// <summary>One launcher attempt as recorded in data\startup-status.json.</summary>
public sealed record StartupAttemptView(
    string? AttemptId,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? ElapsedMs,
    string? Mode,
    bool IsolatedInstance,
    string Outcome,
    string? FailureKind,
    long? ExitCode,
    bool ExitCodeKnown,
    string? ExitCodeText,
    int? ServiceProcessId,
    string? Message,
    DateTimeOffset? RetryAfter,
    IReadOnlyList<string> CodeIntegrityBlockedFiles,
    IReadOnlyList<string> ClaudeConfigDirectories);

public sealed record StartupStatusView(
    bool Available,
    string? ReadError,
    DateTimeOffset? UpdatedAt,
    StartupAttemptView? LastAttempt,
    StartupAttemptView? LastSuccess,
    StartupAttemptView? LastFailure,
    IReadOnlyList<StartupAttemptView> Recent)
{
    public static StartupStatusView Missing(string? readError = null) =>
        new(false, readError, null, null, null, null, []);
}

/// <summary>
/// Reads the launcher-owned startup status file. The service never writes it;
/// a missing or malformed file is reported as such instead of being guessed.
/// </summary>
public static class StartupStatusReader
{
    public const string FileName = "startup-status.json";
    private static readonly Regex FragmentPattern = new(
        "(https?://[^\\s\"'<>#]+)#[^\\s\"'<>]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static StartupStatusView Read(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FileName);
        try
        {
            if (!File.Exists(path))
            {
                return StartupStatusView.Missing();
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return StartupStatusView.Missing("startup_status_not_object");
            }

            var recent = new List<StartupAttemptView>();
            if (root.TryGetProperty("recent", out var items))
            {
                foreach (var item in items.ValueKind == JsonValueKind.Array
                             ? items.EnumerateArray()
                             : Enumerable.Repeat(items, items.ValueKind == JsonValueKind.Object ? 1 : 0))
                {
                    if (ReadAttempt(item) is { } attempt)
                    {
                        recent.Add(attempt);
                    }
                }
            }

            return new StartupStatusView(
                true,
                null,
                ReadDate(root, "updatedAt"),
                root.TryGetProperty("lastAttempt", out var last) ? ReadAttempt(last) : null,
                root.TryGetProperty("lastSuccess", out var success) ? ReadAttempt(success) : null,
                root.TryGetProperty("lastFailure", out var failure) ? ReadAttempt(failure) : null,
                recent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return StartupStatusView.Missing(exception.GetType().Name);
        }
    }

    /// <summary>
    /// Builds the diagnostics row shown in the dashboard's existing source
    /// list. The current service is running when this is read, so the row is
    /// healthy; earlier failures are reported in the message, not hidden.
    /// </summary>
    public static SourceDiagnostic BuildDiagnostic(
        StartupStatusView status,
        DateTimeOffset serviceStartedAt,
        DateTimeOffset now)
    {
        var parts = new List<string>
        {
            $"本次服务启动于 {Local(serviceStartedAt)}。"
        };
        if (!status.Available)
        {
            parts.Add(status.ReadError is null
                ? "未找到启动器记录（startup-status.json）；本次可能不是由桌面快捷方式的启动器拉起。"
                : $"启动器记录无法读取（{status.ReadError}）。");
        }
        else
        {
            if (status.LastAttempt is { } last)
            {
                parts.Add($"最近一次启动尝试：{Local(last.FinishedAt)} {DescribeOutcome(last)}。");
            }

            if (status.LastFailure is { } failure
                && (status.LastAttempt is null || failure.AttemptId != status.LastAttempt.AttemptId))
            {
                parts.Add($"最近一次失败：{Local(failure.FinishedAt)} {DescribeOutcome(failure)}。");
            }

            var failures7d = status.Recent.Count(
                item => item.Outcome == "failed"
                        && item.FinishedAt is { } at
                        && now - at <= TimeSpan.FromDays(7));
            if (failures7d > 0)
            {
                parts.Add($"近 7 天启动失败 {failures7d} 次。");
            }
        }

        return new SourceDiagnostic(
            "tokenscope-startup",
            "tokenscope",
            "healthy",
            string.Join(" ", parts),
            now,
            status.Recent.Count,
            status.Recent.Count(static item => item.Outcome == "failed"),
            0,
            100,
            LastAttemptAt: status.LastAttempt?.FinishedAt,
            LastSuccessAt: status.LastSuccess?.FinishedAt,
            LastFailureCode: status.LastFailure?.FailureKind);
    }

    public static string DescribeOutcome(StartupAttemptView attempt) =>
        attempt.Outcome switch
        {
            "ready" => $"冷启动就绪（{FormatElapsed(attempt.ElapsedMs)}）",
            "reused" => "复用已运行的服务",
            "failed" => attempt.FailureKind switch
            {
                "code_integrity_blocked" =>
                    "被 Windows 智能应用控制拦截（0x800711C7，未签名文件的云端信誉判定）"
                    + (attempt.CodeIntegrityBlockedFiles.Count > 0
                        ? "，被拦截文件：" + string.Join("、", attempt.CodeIntegrityBlockedFiles)
                        : string.Empty),
                "service_exited" => $"服务进程启动后退出（退出码 {attempt.ExitCodeText ?? "未知"}）",
                "readiness_timeout" => "服务 60 秒内未就绪",
                "missing_files" => "安装文件缺失",
                "startup_lock_timeout" => "另一次启动未完成",
                "browser_missing" => "未找到 Chrome",
                _ => "启动器出错"
            },
            _ => attempt.Outcome
        };

    private static StartupAttemptView? ReadAttempt(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var files = new List<string>();
        if (element.TryGetProperty("codeIntegrityEvents", out var events))
        {
            foreach (var item in events.ValueKind == JsonValueKind.Array
                         ? events.EnumerateArray()
                         : Enumerable.Repeat(events, events.ValueKind == JsonValueKind.Object ? 1 : 0))
            {
                if (ReadString(item, "file") is { Length: > 0 } file
                    && !files.Contains(file, StringComparer.OrdinalIgnoreCase))
                {
                    files.Add(file);
                }
            }
        }

        var claudeDirectories = (ReadString(element, "claudeConfigDir") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new StartupAttemptView(
            ReadString(element, "attemptId"),
            ReadDate(element, "startedAt"),
            ReadDate(element, "finishedAt"),
            ReadLong(element, "elapsedMs"),
            ReadString(element, "mode"),
            element.TryGetProperty("isolatedInstance", out var isolated) && isolated.ValueKind == JsonValueKind.True,
            ReadString(element, "outcome") ?? "unknown",
            ReadString(element, "failureKind"),
            ReadLong(element, "exitCode"),
            element.TryGetProperty("exitCodeKnown", out var known) && known.ValueKind == JsonValueKind.True,
            ReadString(element, "exitCodeText"),
            ReadLong(element, "serviceProcessId") is { } pid ? (int)pid : null,
            Redact(ReadString(element, "message")),
            ReadDate(element, "retryAfter"),
            files,
            claudeDirectories);
    }

    private static string? Redact(string? text) =>
        text is null ? null : FragmentPattern.Replace(text, "$1#[REDACTED]");

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadLong(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    private static DateTimeOffset? ReadDate(JsonElement element, string name) =>
        ReadString(element, name) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;

    private static string Local(DateTimeOffset? value) =>
        value is null
            ? "（时间未知）"
            : TimeZoneInfo.ConvertTime(value.Value, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string FormatElapsed(long? elapsedMs) =>
        elapsedMs is null ? "耗时未知" : $"{elapsedMs.Value / 1000d:0.0} 秒";
}
