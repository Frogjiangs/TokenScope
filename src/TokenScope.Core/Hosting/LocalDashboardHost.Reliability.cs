using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Collectors;
using TokenScope.Core.History;
using TokenScope.Core.Reliability;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Hosting;

/// <summary>
/// Startup transparency and quota-sampling coverage (WS-F). The startup view
/// combines the launcher's own record (data\startup-status.json) with the
/// service run journal; the coverage view explains every gap in the official
/// quota timeline instead of leaving it to be guessed or drawn as zero.
/// </summary>
public sealed partial class LocalDashboardHost
{
    private RuntimeJournal? _runtimeJournal;
    private string? _reliabilityDataDirectory;
    private DateTimeOffset _serviceStartedAt = DateTimeOffset.UtcNow;
    private Func<IReadOnlyList<string>>? _claudeProjectRoots;
    private string? _codexSessionsRoot;
    private string? _codexArchiveRoot;
    private long _startupStatusStamp;
    private CodexQuotaCollectorOptions _quotaCadence = new();

    public void AttachReliability(
        RuntimeJournal journal,
        string dataDirectory,
        DateTimeOffset serviceStartedAt,
        Func<IReadOnlyList<string>>? claudeProjectRoots,
        string? codexSessionsRoot,
        string? codexArchiveRoot,
        CodexQuotaCollectorOptions? quotaCadence = null)
    {
        _runtimeJournal = journal;
        _reliabilityDataDirectory = dataDirectory;
        _serviceStartedAt = serviceStartedAt;
        _claudeProjectRoots = claudeProjectRoots;
        _codexSessionsRoot = codexSessionsRoot;
        _codexArchiveRoot = codexArchiveRoot;
        _quotaCadence = quotaCadence ?? new CodexQuotaCollectorOptions();
    }

    private Func<HistorySourceInventorySnapshot?>? _getHistorySourceInventory;
    private ClaudeAttributionWorkerStatus? _claudeAttributionWorker;

    public void ReportClaudeAttributionWorker(ClaudeAttributionWorkerStatus status) =>
        Volatile.Write(ref _claudeAttributionWorker, status);

    private Action? _requestExit;

    /// <summary>
    /// Lets an authenticated local caller ask the desktop shell for the same orderly exit as its
    /// tray menu, so an update does not need someone at the screen.
    /// </summary>
    public void AttachExitRequest(Action requestExit) => _requestExit = requestExit;

    public void AttachHistorySourceInventory(Func<HistorySourceInventorySnapshot?> inventory) =>
        _getHistorySourceInventory = inventory;

    /// <summary>
    /// Explains archive changes separately from work still pending.
    /// </summary>
    internal static string? DescribeHistorySourceInventory(HistorySourceInventorySnapshot? inventory)
    {
        if (inventory is null)
        {
            return null;
        }

        var parts = new List<string>();
        if (inventory.CheckpointedSourcesMissing > 0)
        {
            parts.Add($"回放完成后才被 Codex 压缩的原文件：{inventory.CompletedBeforeCompression} 个，已入账数据不受影响。");
            var missing = inventory.UnfinishedWithoutReplacement > 0
                ? $"（其中 {inventory.UnfinishedWithoutReplacement} 个找不到替代文件）"
                : string.Empty;
            parts.Add($"原路径已变更、仍未完成回放的来源：{inventory.UnfinishedRelocations} 个{missing}。");
        }

        if (inventory.DeferredForkSources > 0)
        {
            var waits = new List<string>();
            if (inventory.DeferredWaitingOnCompressedParent > 0) waits.Add($"{inventory.DeferredWaitingOnCompressedParent} 个的父会话只剩 .jsonl.zst");
            if (inventory.DeferredWaitingOnMissingParent > 0) waits.Add($"{inventory.DeferredWaitingOnMissingParent} 个的父会话找不到");
            if (inventory.DeferredWaitingOnParentReplay > 0) waits.Add($"{inventory.DeferredWaitingOnParentReplay} 个在等父会话先完成回放");
            if (inventory.DeferredOther > 0) waits.Add($"{inventory.DeferredOther} 个因分叉关系无法确认");
            parts.Add($"{inventory.DeferredForkSources} 个分叉/子代理会话暂不能精确回放（{string.Join("，", waits)}）；它们的父会话或自身不变时不再反复读取。");
        }

        if (inventory.CompressedSources > 0)
        {
            parts.Add(inventory.CompressedSourcePolicy == "counted_not_read"
                ? $"本机共有 {inventory.CompressedSources} 个 .jsonl.zst 压缩会话，目前只计数、不读取。"
                : $"本机共有 {inventory.CompressedSources} 个 .jsonl.zst 压缩会话；只有阻塞回放的那些会被原样解码（其余计数、不读取）。");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    internal static string? DescribeOversizedHistoryLines(
        OversizedHistoryLineCounts counts,
        long skippedTokenCapableLines)
    {
        var parts = new List<string>();
        if (counts.NonTokenRecordsSkipped > 0)
        {
            parts.Add($"{counts.NonTokenRecordsSkipped} 处超过 16 MiB 的非用量记录（如上下文压缩历史）已跳过，用量链不受影响、会话其余内容照常入账");
        }

        if (skippedTokenCapableLines > 0 || counts.TokenCapableChunks > 0)
        {
            parts.Add($"{Math.Max(skippedTokenCapableLines, counts.TokenCapableChunks)} 处无法判定类型的超长记录已跳过，其后的用量链从下一条记录重新定基");
        }

        if (counts.FailClosedSources > 0)
        {
            parts.Add($"{counts.FailClosedSources} 个会话因含可能带用量的超长记录而暂停精确回放");
        }

        return parts.Count == 0 ? null : string.Join("；", parts) + "。";
    }

    /// <summary>
    /// Re-reads the launcher record when it changed and republishes the
    /// "tokenscope-startup" diagnostics row. The launcher writes the record
    /// after the service is ready, so this runs again after startup.
    /// </summary>
    public async Task<bool> RefreshStartupDiagnosticAsync(CancellationToken cancellationToken = default)
    {
        var dataDirectory = _reliabilityDataDirectory;
        if (dataDirectory is null)
        {
            return false;
        }

        var path = Path.Combine(dataDirectory, StartupStatusReader.FileName);
        var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : -1;
        if (Interlocked.Read(ref _startupStatusStamp) == stamp && stamp != 0)
        {
            return false;
        }

        var status = StartupStatusReader.Read(dataDirectory);
        await _repository.UpsertRuntimeSourceDiagnosticAsync(
            StartupStatusReader.BuildDiagnostic(status, _serviceStartedAt, DateTimeOffset.UtcNow),
            cancellationToken);
        Interlocked.Exchange(ref _startupStatusStamp, stamp);
        return true;
    }

    private void MapReliabilityEndpoints(WebApplication app)
    {
        app.MapGet("/api/v1/reliability/fixture-sources", () =>
            _fixtureSources is { } fixture ? Results.Ok(fixture.Status) : Results.NotFound());

        app.MapGet(
            "/api/v1/reliability/startup",
            async (CancellationToken token) =>
            {
                var dataDirectory = _reliabilityDataDirectory;
                var launcher = dataDirectory is null
                    ? StartupStatusView.Missing("data_directory_unknown")
                    : StartupStatusReader.Read(dataDirectory);
                var journal = _runtimeJournal;
                var runs = journal is null
                    ? Array.Empty<ServiceRunRecord>()
                    : await journal.GetRecentRunsAsync(10, token);
                IReadOnlyList<string> claudeRoots;
                try
                {
                    claudeRoots = _claudeProjectRoots?.Invoke() ?? Array.Empty<string>();
                }
                catch
                {
                    claudeRoots = Array.Empty<string>();
                }

                var inheritedClaudeConfig = _fixtureSources is null
                    ? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
                    : null;
                return Results.Ok(
                    new
                    {
                        contractId = "tokenscope.startup-status.v1",
                        generatedAt = DateTimeOffset.UtcNow,
                        service = new
                        {
                            runId = journal?.CurrentRunId,
                            startedAt = _serviceStartedAt,
                            processId = Environment.ProcessId,
                            claudeConfigDirEnvironment = string.IsNullOrWhiteSpace(inheritedClaudeConfig)
                                ? Array.Empty<string>()
                                : inheritedClaudeConfig.Split(
                                    ';',
                                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                            claudeProjectRoots = claudeRoots,
                            claudeRootsNote = _fixtureSources is not null
                                ? "夹具模式：只读取夹具内的 Claude 来源。"
                                : string.IsNullOrWhiteSpace(inheritedClaudeConfig)
                                    ? "未继承 CLAUDE_CONFIG_DIR；Claude 采集根由默认目录决定。"
                                    : "服务继承了启动进程的 CLAUDE_CONFIG_DIR；它决定 Claude 采集读哪些根目录。",
                            codexSessionsRoot = _codexSessionsRoot,
                            codexArchiveRoot = _codexArchiveRoot
                        },
                        launcher,
                        lastAttemptSummary = launcher.LastAttempt is { } last
                            ? StartupStatusReader.DescribeOutcome(last)
                            : null,
                        lastFailureSummary = launcher.LastFailure is { } failure
                            ? StartupStatusReader.DescribeOutcome(failure)
                            : null,
                        recentRuns = runs,
                        claudeAttributionWorker = Volatile.Read(ref _claudeAttributionWorker),
                        diagnosticWrites = dataDirectory is null ? null : RuntimeDiagnosticPublisher.Read(dataDirectory)
                    });
            });
        app.MapGet(
            "/api/v1/quota/sampling-coverage",
            async (int? hours, CancellationToken token) =>
            {
                var journal = _runtimeJournal;
                if (journal is null)
                {
                    return Results.Json(
                        new { error = "Runtime journal is not attached in this host." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var span = TimeSpan.FromHours(Math.Clamp(hours ?? 168, 1, 90 * 24));
                var to = DateTimeOffset.UtcNow;
                var cadence = new QuotaSamplingCadence(
                    (int)_quotaCadence.ActiveInterval.TotalSeconds,
                    (int)_quotaCadence.IdleInterval.TotalSeconds,
                    (int)_quotaCadence.NoProcessInterval.TotalSeconds);
                return Results.Ok(
                    await journal.GetQuotaSamplingCoverageAsync(to - span, to, cadence, token));
            });
    }
}
