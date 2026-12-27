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
    private ClaudeQuotaSignalCollector? _claudeQuotaSignals;
    private CancellationTokenSource? _claudeQuotaSignalCancellation;
    private Task? _claudeQuotaSignalTask;

    /// <summary>Connects a signal collector whose lifetime the caller owns (tests, tools).</summary>
    public void AttachClaudeQuotaSignals(ClaudeQuotaSignalCollector collector)
    {
        _claudeQuotaSignals = collector;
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
            return;
        }

        var collector = new ClaudeQuotaSignalCollector(
            new ClaudeQuotaSignalStore(store.DatabasePath),
            _fixtureSources?.ClaudeSignalOptions() ?? ClaudeQuotaSignalOptions.ForCurrentUser(
                Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "claude-quota-seed")));
        collector.StartupReadAhead = _repository.StartupReadAhead;
        AttachClaudeQuotaSignals(collector);
        var cancellation = new CancellationTokenSource();
        _claudeQuotaSignalCancellation = cancellation;
        _claudeQuotaSignalTask = Task.Run(() => collector.RunAsync(cancellation.Token), cancellation.Token);
    }

    private async Task StopClaudeQuotaSignalsAsync()
    {
        if (Interlocked.Exchange(ref _claudeQuotaSignalCancellation, null) is not { } cancellation)
        {
            return;
        }

        await cancellation.CancelAsync();
        try
        {
            if (_claudeQuotaSignalTask is { } task)
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
        }
        finally
        {
            cancellation.Dispose();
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
