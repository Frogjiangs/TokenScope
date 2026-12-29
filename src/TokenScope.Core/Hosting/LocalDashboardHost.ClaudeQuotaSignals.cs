using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Hosting;

/// <summary>
/// Read-only API over the stored Claude quota signals. Nothing here writes:
/// the collector owns ingestion; these endpoints list what was kept and how
/// each reading checks against the T3 event series.
/// </summary>
public sealed partial class LocalDashboardHost
{
    private static readonly TimeSpan DefaultClaudeQuotaSignalStopTimeout = TimeSpan.FromSeconds(5);

    private ClaudeQuotaSignalCollector? _claudeQuotaSignals;
    private bool _claudeQuotaSignalsOwnedByHost;
    private bool _claudeQuotaSignalStopRequested;
    private CancellationTokenSource? _claudeQuotaSignalCancellation;
    private Task? _claudeQuotaSignalTask;

    internal TimeSpan ClaudeQuotaSignalStopTimeout { get; set; } = DefaultClaudeQuotaSignalStopTimeout;
    internal Func<ClaudeQuotaSignalCollector, CancellationToken, Task>? ClaudeQuotaSignalLoopRunner { get; set; }

    private bool HasRunningClaudeQuotaSignalTask => _claudeQuotaSignalTask is { IsCompleted: false };

    /// <summary>Connects a signal collector whose lifetime the caller owns (tests, tools).</summary>
    public void AttachClaudeQuotaSignals(ClaudeQuotaSignalCollector collector)
    {
        _claudeQuotaSignals = collector;
        _claudeQuotaSignalsOwnedByHost = false;
        collector.DataChanged += (_, _) => ReleaseClaudeCodeCache();
    }

    /// <summary>
    /// Starts keeping Claude quota readings next to the Claude store: T3
    /// provider logs rotate away in about ten days, so the collector runs
    /// with the host rather than with the page. A failure here never touches
    /// Claude or Codex monitoring; it shows in the signal status.
    /// </summary>
    private void StartClaudeQuotaSignals(ClaudeCodeStore store)
    {
        if (_claudeQuotaSignals is not null)
        {
            // An injected collector is never taken over; only a host-owned loop
            // stopped by an earlier failure belongs to the host and can resume.
            if (_claudeQuotaSignalsOwnedByHost)
            {
                ResumeHostOwnedClaudeQuotaSignalLoop();
            }

            return;
        }

        var collector = new ClaudeQuotaSignalCollector(
            new ClaudeQuotaSignalStore(store.DatabasePath),
            _fixtureSources?.ClaudeSignalOptions() ?? ClaudeQuotaSignalOptions.ForCurrentUser(
                Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "claude-quota-seed")));
        collector.StartupReadAhead = _repository.StartupReadAhead;
        _claudeQuotaSignals = collector;
        _claudeQuotaSignalsOwnedByHost = true;
        collector.DataChanged += (_, _) => ReleaseClaudeCodeCache();
        StartHostOwnedClaudeQuotaSignalLoop(collector);
    }

    private void StartHostOwnedClaudeQuotaSignalLoop(ClaudeQuotaSignalCollector collector)
    {
        var cancellation = new CancellationTokenSource();
        var runner = ClaudeQuotaSignalLoopRunner;
        _claudeQuotaSignalStopRequested = false;
        _claudeQuotaSignalCancellation = cancellation;
        _claudeQuotaSignalTask = Task.Run(
            () => runner is null
                ? collector.RunAsync(cancellation.Token)
                : runner(collector, cancellation.Token),
            CancellationToken.None);
    }

    private void ResumeHostOwnedClaudeQuotaSignalLoop()
    {
        if (!_claudeQuotaSignalsOwnedByHost || _claudeQuotaSignals is not { } collector)
        {
            return;
        }

        if (_claudeQuotaSignalTask is { IsCompleted: false })
        {
            return;
        }

        Interlocked.Exchange(ref _claudeQuotaSignalCancellation, null)?.Dispose();
        _claudeQuotaSignalTask = null;
        _claudeQuotaSignalStopRequested = false;
        StartHostOwnedClaudeQuotaSignalLoop(collector);
    }

    private async Task ResumeHostOwnedClaudeQuotaSignalLoopAsync(CancellationToken cancellationToken)
    {
        if (!_claudeQuotaSignalsOwnedByHost || _claudeQuotaSignals is not { } collector)
        {
            return;
        }

        if (_claudeQuotaSignalTask is { } existingTask)
        {
            // A host-owned loop that has not been cancelled is already running.
            if (!existingTask.IsCompleted && !_claudeQuotaSignalStopRequested && _claudeQuotaSignalCancellation is not null)
            {
                return;
            }

            // A prior StopClaudeQuotaSignalsAsync timed out while this loop was still winding down.
            // Wait for it to exit completely so its final "stopped" state cannot overwrite the fresh loop.
            if (!existingTask.IsCompleted)
            {
                try
                {
                    await existingTask.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // The cancelled or faulted prior loop has exited; start a fresh loop below.
                }
            }

            if (ReferenceEquals(_claudeQuotaSignalTask, existingTask))
            {
                _claudeQuotaSignalTask = null;
                _claudeQuotaSignalStopRequested = false;
            }
        }

        Interlocked.Exchange(ref _claudeQuotaSignalCancellation, null)?.Dispose();
        StartHostOwnedClaudeQuotaSignalLoop(collector);
    }

    private async Task StopClaudeQuotaSignalsAsync()
    {
        var task = _claudeQuotaSignalTask;
        if (task is not null)
        {
            _claudeQuotaSignalStopRequested = true;
        }

        var cancellation = Interlocked.Exchange(ref _claudeQuotaSignalCancellation, null);
        try
        {
            if (cancellation is not null)
            {
                await cancellation.CancelAsync();
            }

            if (task is null)
            {
                return;
            }

            try
            {
                await task.WaitAsync(ClaudeQuotaSignalStopTimeout);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                // On timeout keep _claudeQuotaSignalTask and _claudeQuotaSignalStopRequested so a later
                // retry or stop awaits its real exit before starting a new loop or clearing pools.
            }
        }
        finally
        {
            cancellation?.Dispose();
            if (task is null)
            {
                _claudeQuotaSignalStopRequested = false;
            }
            else if (task.IsCompleted && ReferenceEquals(_claudeQuotaSignalTask, task))
            {
                _claudeQuotaSignalTask = null;
                _claudeQuotaSignalStopRequested = false;
            }
        }
    }

    private async Task WaitForClaudeQuotaSignalExitAsync()
    {
        if (_claudeQuotaSignalTask is not { } task)
        {
            _claudeQuotaSignalStopRequested = false;
            return;
        }

        try
        {
            await task;
        }
        catch
        {
            // A failed or cancelled collection loop has exited; pool release still follows.
        }
        finally
        {
            if (task.IsCompleted && ReferenceEquals(_claudeQuotaSignalTask, task))
            {
                _claudeQuotaSignalTask = null;
                _claudeQuotaSignalStopRequested = false;
            }
        }
    }

    private void MapClaudeQuotaSignalEndpoints(WebApplication app)
    {
        app.MapGet(
            "/api/v1/claude/quota-signals/status",
            async (CancellationToken token) =>
            {
                if (_claudeQuotaSignals is not { } collector)
                {
                    return ClaudeQuotaSignalsUnavailable();
                }

                var store = collector.Store;
                var status = collector.GetStatus();
                var counts = await store.GetCountsAsync(token);
                var totals = await store.GetTotalsAsync(token);
                var accounts = ClaudeQuotaSignalReader.Accounts(
                    status.Configs,
                    counts,
                    await store.GetAccountLabelsAsync(token));
                var all = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(Limit: 200_000), token);
                var views = ClaudeQuotaSignalReader.Classify(all);
                var resolutions = store.Resolutions;
                return Results.Ok(new
                {
                    generatedAt = DateTimeOffset.UtcNow,
                    schemaVersion = ClaudeQuotaSignalStore.SchemaVersion,
                    collector = status,
                    totals,
                    assignments = store.Summary,
                    counts,
                    accounts,
                    seriesChecks = views
                        .GroupBy(static view => (view.Reading.Source, view.SeriesCheck))
                        .Select(static group => new
                        {
                            source = group.Key.Source,
                            seriesCheck = group.Key.SeriesCheck,
                            readings = group.Count()
                        })
                        .OrderBy(static item => item.source, StringComparer.Ordinal)
                        .ThenBy(static item => item.seriesCheck, StringComparer.Ordinal)
                        .ToArray(),
                    quarantinedObservations = resolutions.Count(pair => pair.Value.Reason != null),
                    quarantine = resolutions.Where(pair => pair.Value.Reason != null)
                        .GroupBy(pair => pair.Value.Reason)
                        .Select(group => new { reason = group.Key, observations = group.Count() }).ToArray()
                });
            });
        app.MapGet(
            "/api/v1/claude/quota-signals",
            async (string? account, string? scope, string? source, DateTimeOffset? from, DateTimeOffset? to,
                int? limit, CancellationToken token) =>
            {
                if (_claudeQuotaSignals is not { } collector)
                {
                    return ClaudeQuotaSignalsUnavailable();
                }

                var store = collector.Store;
                string? accountHash = null;
                var unassigned = string.Equals(account, ClaudeDesktopAccounts.Unassigned, StringComparison.OrdinalIgnoreCase);
                if (!unassigned && account is not null && !string.Equals(account, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var accounts = ClaudeQuotaSignalReader.Accounts(
                        collector.GetStatus().Configs,
                        await store.GetCountsAsync(token),
                        await store.GetAccountLabelsAsync(token));
                    var (resolved, error) = ClaudeQuotaSignalReader.ResolveAccount(account, accounts);
                    if (resolved is null)
                    {
                        return Results.BadRequest(new { error });
                    }

                    accountHash = resolved;
                }

                var rows = await store.GetReadingsAsync(
                    new ClaudeQuotaSignalQuery(
                        accountHash,
                        unassigned,
                        string.IsNullOrWhiteSpace(scope) ? null : scope.Trim().ToLowerInvariant(),
                        string.IsNullOrWhiteSpace(source) ? null : source.Trim().ToLowerInvariant(),
                        from,
                        to,
                        Math.Clamp(limit ?? 2000, 1, 50_000)),
                    token);
                var views = ClaudeQuotaSignalReader.Classify(rows);
                return Results.Ok(new
                {
                    generatedAt = DateTimeOffset.UtcNow,
                    account = account ?? "all",
                    accountHash,
                    rows = views.Select(static view => new
                    {
                        view.Reading.ObservedAt,
                        view.Reading.Source,
                        view.Reading.SourceDetail,
                        view.Reading.Instance,
                        view.Reading.AccountHash,
                        view.Reading.ClaimedAccountHash,
                        view.Reading.QuarantineReason,
                        view.Reading.OrgHash,
                        view.Reading.AccountBasis,
                        view.Reading.AccountCheck,
                        view.Reading.PlanType,
                        view.Reading.RateLimitTier,
                        view.Reading.EventStatus,
                        view.Reading.WindowKey,
                        view.Reading.LimitScope,
                        view.Reading.ScopeModel,
                        view.Reading.UsedPercent,
                        view.Reading.ValueRaw,
                        view.Reading.ValueScale,
                        view.Reading.ValuePrecision,
                        view.Reading.Rounding,
                        view.Reading.ResolutionPoints,
                        view.Reading.ReportedPercent,
                        view.Reading.ResetsAt,
                        view.Reading.WindowStatus,
                        view.Reading.IsActive,
                        view.Reading.PreviousFetchAt,
                        view.Reading.IngestedAt,
                        view.SeriesCheck,
                        view.Quarantined
                    }).ToArray(),
                    quarantinedObservations = views
                        .Where(static view => view.Quarantined)
                        .Select(static view => view.Reading.ObservationKey)
                        .Distinct(StringComparer.Ordinal)
                        .Count()
                });
            });
    }

    private static IResult ClaudeQuotaSignalsUnavailable() =>
        Results.Json(
            new
            {
                error = "Claude 额度信号采集尚未启动。",
                state = "unavailable"
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
}
