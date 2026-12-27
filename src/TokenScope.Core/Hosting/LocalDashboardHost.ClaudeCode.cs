using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private static readonly TimeSpan ClaudeOverviewCacheLifetime =
        TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _claudeOverviewGate = new(1, 1);
    private ClaudeCodeAnalyticsService? _claudeAnalytics;
    private ClaudeCodeCollector? _claudeCollector;
    private ClaudeCodeOverview? _cachedClaudeOverview;
    private long _claudeOverviewCachedAtTimestamp;

    /// <summary>
    /// Connects the Claude Code provider. The desktop composition root owns
    /// the collector lifetime; the host only reads its store.
    /// </summary>
    public void AttachClaudeCode(ClaudeCodeStore store, ClaudeCodeCollector collector) =>
        AttachClaudeCode(store, collector, desktopDataRoot: null);

    internal void AttachClaudeCode(ClaudeCodeStore store, ClaudeCodeCollector collector, string? desktopDataRoot)
    {
        _claudeCollector = collector;
        collector.Metrics = _runtimeMetrics;
        _claudePage = new ClaudePageBook(store.DatabasePath, _runtimeMetrics, () => _claudeQuotaSignals?.Store.ForecastBindings);
        _claudeAnalytics = new ClaudeCodeAnalyticsService(
            store, collector.GetStatus, _fixtureSources?.DesktopDataRoot ?? desktopDataRoot,
            ReadClaudeProjectionAsync, _fixtureSources)
        {
            QuotaSource = () => _claudeQuotaSignals,
            Book = _claudePage
        };
        _t3CodeAnalytics.AttachClaudeLedger(store, collector.GetStatus);
        collector.DataChanged += (_, _) =>
        {
            ReleaseClaudeCodeCache();
            _claudePageNews.Release();
        };
        StartClaudeQuotaSignals(store);
    }

    // Mirror T3CodeAnalyticsService.ResolveLocations: a custom T3 home replaces
    // its defaults for projection reads, not for native Claude root discovery.
    private async Task<IReadOnlyList<ClaudeT3TurnRef>?> ReadClaudeProjectionAsync(CancellationToken token)
    {
        if (_fixtureSources is { } fixture)
            return await T3ClaudeTurnReader.ReadAsync([fixture.T3Home], token, fixture);
        // The overview follows these turns in T3's own log. They are only read again where that does not say enough.
        if (await _t3CodeAnalytics.ReadClaudeTurnsAsync(token) is { } followed) return followed;
        var home = Environment.GetEnvironmentVariable("T3CODE_HOME");
        return await T3ClaudeTurnReader.ReadAsync(
            string.IsNullOrWhiteSpace(home)
                ? ClaudeRootDiscoveryOptions.FromEnvironment().T3Homes.Select(item => item.Path)
                : [home], token);
    }

    private ClaudePageBook? _claudePage;
    private readonly SemaphoreSlim _claudePageNews = new(0);

    // Keeps the ledger of the Claude page at hand: all of it after the start, then what each commit of the collector has
    // brought. A request reads what is still missing by itself.
    private async Task FollowClaudePageAsync(CancellationToken token)
    {
        if (_claudePage is not { } book) return;
        try
        {
            // The responses T3 names are looked up once, so that the first request need not. T3 is read meanwhile.
            var naming = Task.Run(() => ReadClaudeProjectionAsync(token), token);
            (await book.OpenAsync(DateTimeOffset.UtcNow, null, token))?.Dispose();
            IReadOnlyList<ClaudeT3TurnRef>? turns = null;
            try { turns = await naming; }
            catch (Exception) when (!token.IsCancellationRequested) { }
            while (true)
            {
                (await book.OpenAsync(DateTimeOffset.UtcNow, turns, token))?.Dispose();
                turns = null;
                await _claudePageNews.WaitAsync(token);
                // One read for everything that has come so far.
                while (_claudePageNews.Wait(0)) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void MapClaudeCodeEndpoints(WebApplication app)
    {
        var stopping = app.Lifetime.ApplicationStopping;
        app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => FollowClaudePageAsync(stopping)));
        app.MapGet(
            "/api/v1/claude/overview",
            async Task<IResult> (string? account, string? tz, string? range, DateTimeOffset? overlapTo,
                CancellationToken token) =>
            {
                if (_claudeAnalytics is null) return ClaudeCodeUnavailable();
                if (tz is null && range is null && overlapTo is null)
                    return Results.Ok(await GetCachedClaudeOverviewAsync(token, account));
                try
                {
                    return Results.Ok(await _claudeAnalytics.GetOverviewAsync(
                        cancellationToken: token, accountScope: account, tz: tz, range: range, overlapTo: overlapTo));
                }
                catch (ArgumentException e) when (e.ParamName is "tz" or "range" or "overlapTo")
                {
                    return Results.BadRequest(new { error = e.Message });
                }
            });
        app.MapGet(
            "/api/v1/claude/timeline",
            async (int? hours, int? bucketMinutes, string? window, string? account, CancellationToken token) =>
                _claudeAnalytics is null
                    ? ClaudeCodeUnavailable()
                    : Results.Ok(
                        await _claudeAnalytics.GetTimelineAsync(
                            hours ?? 24,
                            bucketMinutes ?? 15,
                            currentWindow: string.Equals(window, "current", StringComparison.OrdinalIgnoreCase),
                            cancellationToken: token, accountScope: account)));
        app.MapGet(
            "/api/v1/claude/attribution",
            async (int? records, string? evidence, string? account, CancellationToken token) =>
                _claudeAnalytics is null
                    ? ClaudeCodeUnavailable()
                    : Results.Ok(
                        await _claudeAnalytics.GetAttributionReportAsync(
                            Math.Clamp(records ?? 0, 0, 500),
                            string.IsNullOrWhiteSpace(evidence) ? null : evidence.Trim(),
                            string.IsNullOrWhiteSpace(account) ? null : account.Trim(),
                            token)));
        app.MapGet(
            "/api/v1/claude/sessions",
            async (int? limit, string? account, CancellationToken token) =>
                _claudeAnalytics is null
                    ? ClaudeCodeUnavailable()
                    : Results.Ok(
                        await _claudeAnalytics.GetSessionsAsync(
                            limit ?? 100,
                            cancellationToken: token, accountScope: account)));
        app.MapPost(
            "/api/v1/claude/budgets",
            async (HttpRequest request, string? account, CancellationToken token) =>
            {
                if (_claudeAnalytics is null)
                {
                    return ClaudeCodeUnavailable();
                }

                if (account is not null && !ClaudeCodeAnalyticsService.IsNamedAccount(account))
                    return Results.BadRequest(new { error = "请选择具体账户再设置上限。" });
                account = account?.ToLowerInvariant();
                ClaudeBudgets? budgets;
                try
                {
                    budgets = await JsonSerializer.DeserializeAsync<ClaudeBudgets>(
                        request.Body,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web),
                        token);
                }
                catch (JsonException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }

                if (budgets is null
                    || budgets.FiveHourUsd is < 0 or > 100_000
                    || budgets.WeeklyUsd is < 0 or > 1_000_000)
                {
                    return Results.BadRequest(new { error = "预算必须是 0 到合理上限之间的美元金额。" });
                }

                await _claudeAnalytics.SetBudgetsAsync(
                    budgets.FiveHourUsd,
                    budgets.WeeklyUsd,
                    token, account);
                ReleaseClaudeCodeCache();
                return Results.Ok(await GetCachedClaudeOverviewAsync(token, account));
            });
        app.MapPost(
            "/api/v1/claude/calibration",
            async (HttpRequest request, string? account, CancellationToken token) =>
            {
                if (_claudeAnalytics is null)
                {
                    return ClaudeCodeUnavailable();
                }

                if (account is not null && !ClaudeCodeAnalyticsService.IsNamedAccount(account))
                    return Results.BadRequest(new { error = "请选择具体账户再校准。" });
                account = account?.ToLowerInvariant();
                ClaudeCalibrationInput? input;
                try
                {
                    input = await JsonSerializer.DeserializeAsync<ClaudeCalibrationInput>(
                        request.Body,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web),
                        token);
                }
                catch (JsonException exception)
                {
                    return Results.BadRequest(new { error = exception.Message });
                }

                if (input is null
                    || (input.FiveHourPercent is { } percent
                        && (!double.IsFinite(percent) || percent < 0 || percent > 100)))
                {
                    return Results.BadRequest(new { error = "百分比必须在 0 到 100 之间。" });
                }

                await _claudeAnalytics.RecordFiveHourCalibrationAsync(
                    input.FiveHourPercent,
                    cancellationToken: token, accountKey: account);
                ReleaseClaudeCodeCache();
                return Results.Ok(await GetCachedClaudeOverviewAsync(token, account));
            });
        app.MapPost(
            "/api/v1/claude/rescan",
            async (string? account, CancellationToken token) =>
            {
                if (_claudeCollector is null || _claudeAnalytics is null)
                {
                    return ClaudeCodeUnavailable();
                }

                // The live watcher already follows every transcript; a manual
                // scan re-reads them all from the start, so it can repair
                // anything an earlier pass missed, and says what it found.
                var scan = await _claudeCollector.RescanAllAsync(token);
                ReleaseClaudeCodeCache();
                return Results.Ok(
                    new ClaudeRescanResponse(scan, await GetCachedClaudeOverviewAsync(token, account)));
            });
    }

    private async Task<ClaudeCodeOverview> GetCachedClaudeOverviewAsync(
        CancellationToken cancellationToken, string? account = null)
    {
        if (account is not null && account != "all")
            return await _claudeAnalytics!.GetOverviewAsync(cancellationToken: cancellationToken, accountScope: account);
        var cached = Volatile.Read(ref _cachedClaudeOverview);
        var cachedAt = Interlocked.Read(ref _claudeOverviewCachedAtTimestamp);
        var now = DateTimeOffset.UtcNow;
        var signals = _claudeQuotaSignals?.GetStatus();
        if (cached is not null
            && cachedAt != 0
            && Stopwatch.GetElapsedTime(cachedAt) < ClaudeOverviewCacheLifetime
            && cached.QuotaSummary?.CollectorState == signals?.State
            && cached.QuotaSummary?.LastPassAt == signals?.LastPassAt
            && !cached.AccountModels.SelectMany(row => row.Quota?.Pools ?? []).Any(pool =>
                pool.FullPercent is not null && (pool.ResetsAt <= now ||
                    pool.RemainingPercent is not null && now - pool.ObservedAt > TimeSpan.FromMinutes(15))))
        {
            return cached;
        }

        await _claudeOverviewGate.WaitAsync(cancellationToken);
        try
        {
            cached = await _runtimeMetrics.MeasureAsync(
                "dashboard.query.claude_overview",
                async () => await _claudeAnalytics!.GetOverviewAsync(
                    cancellationToken: cancellationToken));
            Volatile.Write(ref _cachedClaudeOverview, cached);
            Interlocked.Exchange(
                ref _claudeOverviewCachedAtTimestamp,
                Stopwatch.GetTimestamp());
            return cached;
        }
        finally
        {
            _claudeOverviewGate.Release();
        }
    }

    private void ReleaseClaudeCodeCache()
    {
        Volatile.Write(ref _cachedClaudeOverview, null);
        Interlocked.Exchange(ref _claudeOverviewCachedAtTimestamp, 0);
    }

    private static IResult ClaudeCodeUnavailable() =>
        Results.Json(
            new
            {
                error = "Claude Code 监测尚未启动。",
                state = "unavailable"
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
}
