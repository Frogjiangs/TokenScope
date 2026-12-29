using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Forecast;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    // The provider workers own identity, pool attribution and freshness. Supply
    // these readers at composition time, never via HTTP or provider-wide sums.
    internal delegate Task<OverviewQuota> OverviewQuotaReader(DateTimeOffset at, int days, CancellationToken token);
    internal OverviewQuotaReader? OverviewClaudeQuota { get; set; }
    internal OverviewQuotaReader? OverviewGoogleQuota { get; set; }
    internal TimeProvider? OverviewClock { get; set; }

    private readonly SemaphoreSlim _codexLedgerGate = new(1, 1);
    private readonly SemaphoreSlim _claudeLedgerGate = new(1, 1);
    // Its rows name no account, so somebody signing in with another one leaves it as it is.
    private sealed record CodexOverviewCache(long Usage, bool Warm, DateTimeOffset At, DateTimeOffset Through, OverviewLedger Ledger)
    {
        public bool SameWindow(bool warm, DateTimeOffset at) =>
            Warm == warm && at >= At - TelemetryRepository.OverviewClockMargin && at < Through;
        public bool Covers(long usage, bool warm, DateTimeOffset at) => Usage == usage && SameWindow(warm, at);
    }
    private volatile CodexOverviewCache? _codexLedgerCache;
    private readonly OverviewProjection _overviewProjection = new();
    private OverviewLedger? _claudeLedgerCache;
    // Lets other background loops ask whether anyone is looking at the page.
    private OverviewSnapshotService? _overviewSnapshots;
    private volatile OverviewQuery? _localBootstrap;

    // Native surfaces share the prewarmed local view. They never issue an HTTP
    // loopback request, open the database or opt the user into foreground work.
    public QuickLookSnapshot? PeekQuickLook() => _localBootstrap is { } query
        ? _overviewSnapshots?.PeekQuickLook(query) : null;

    private void MapOverviewEndpoints(WebApplication app)
    {
        var stopping = app.Lifetime.ApplicationStopping;
        var service = new OverviewSnapshotService(_snapshotRevisions,
            (query, at, token) => _runtimeMetrics.MeasureAsync("overview.read", () => ReadOverviewAsync(query, at, token)),
            stopping,
            clock: OverviewClock,
            startup: _repository.StartupReadAhead,
            pacing: new OverviewRebuildPacing(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20),
                TimeSpan.FromMinutes(3))
            {
                // The loop below looks once a second. A little less, so that it is not a few milliseconds early.
                ViewedLeast = TimeSpan.FromSeconds(0.9), IdleLeast = TimeSpan.FromSeconds(3.9)
            },
            sources: OverviewSources(), accountHeld: OverviewAccountHeld,
            quotaFile: _t3CodeAnalytics.KeepsTurns ? Path.Combine(_repository.DatabaseDirectory, QuotaFigureBook.FileName) : null);
        _overviewSnapshots = service;
        // Read beside the start of the server. Whoever asks for T3 waits for it.
        _lastTurnsRead = Task.Run(() => _t3CodeAnalytics.StandInLastTurns(_repository.DatabaseDirectory, _snapshotRevisions));
        foreach (var route in new[] { "bootstrap", "snapshot", "quota-history", "token-flow" })
        {
            bool awaitFreshRange = route is "quota-history" or "token-flow";
            app.MapGet("/api/v1/overview/" + route, async Task<IResult> (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var query = OverviewQuery.Parse(route, context.Request.Query);
                if (query is null) return Results.BadRequest(new { error = "invalid_query" });
                while (true)
                {
                    context.RequestAborted.ThrowIfCancellationRequested();
                    var snapshot = awaitFreshRange
                        ? await service.GetRangeAsync(query, context.RequestAborted)
                        : route == "bootstrap" && context.Request.Headers.TryGetValue("X-TokenScope-After", out var after)
                            ? await service.AfterPendingAsync(query, after.ToString(), context.RequestAborted)
                            : service.Get(query);
                    var payload = snapshot.Payload(query);
                    // Older clients intentionally reject extra bootstrap fields.
                    if (route == "bootstrap" && context.Request.Headers["X-TokenScope-QuickLook"] == "1" &&
                        snapshot.Data.QuickLook is { } look)
                        payload["quickLook"] = look.At(DateTimeOffset.UtcNow);
                    if (route is "bootstrap" or "snapshot" && context.Request.Headers["X-TokenScope-Quota"] == "1"
                        && service.Quota.Peek(DateTimeOffset.UtcNow) is { } figures)
                        payload["quota"] = figures;
                    if (route is "bootstrap" or "quota-history" && context.Request.Headers["X-TokenScope-History-Refs"] == "1")
                        payload["historyMembers"] = service.Quota.HistoryMembers(snapshot.Data.Quota);
                    if (route == "bootstrap" && IsExactHeaderFlagEnabled(context.Request.Headers, "X-TokenScope-Harnesses"))
                        payload["harnessSummary"] = await ReadHarnessBootstrapSummaryAsync(query.Zone, snapshot.AsOf, context.RequestAborted);
                    // A failed login scan can finish while composing this response
                    // and withdraw a carried row without advancing the scope.
                    if (snapshot.PendingWithdrawal(OverviewAccountHeld) == SnapshotSource.None
                        && _snapshotRevisions.Capture().ScopeEpoch == snapshot.Fence.ScopeEpoch)
                        return Results.Json(payload);
                }
            });
        }
        long lastHeroCalTriggerTicks = 0;
        app.MapGet("/api/v1/overview/hero-estimates", async Task<IResult> (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var fence = _snapshotRevisions.Capture();
            var policy = ResolveUnifiedForecastRolloutPolicy();
            var lead = policy.IsEnabled("openai") ? null
                : await _repository.ReadOverviewLeadAsync(DateTimeOffset.UtcNow, context.RequestAborted);
            // After the read: a reading stored while it ran is not one from the future.
            var at = DateTimeOffset.UtcNow;
            var seed = Volatile.Read(ref _lastDisplay);
            var cachedFull = Volatile.Read(ref _cachedQuotaV2)?.Value;
            var matched = seed is null || lead is null || lead.ObservedAt > at ? null : MatchCapacityPreview(seed, lead, at);
            // If OpenAI calibration is missing or lagged behind a live percent change, kick off a debounced background refresh
            // while immediately returning resilient estimates scaled from the last proven round calibration.
            if (matched is null && lead is not null)
            {
                var nowTicks = at.UtcTicks;
                var prevTicks = Volatile.Read(ref lastHeroCalTriggerTicks);
                if (nowTicks - prevTicks >= TimeSpan.FromSeconds(15).Ticks
                    && Interlocked.CompareExchange(ref lastHeroCalTriggerTicks, nowTicks, prevTicks) == prevTicks)
                {
                    _ = Task.Run(async () => { try { await GetQuotaForecastAsync(stopping); } catch { } });
                }
            }
            var legacyGoogle = !policy.IsEnabled("google");
            if (legacyGoogle) await _lastTurnsRead;
            // Before the calls: if the first reading takes their place in between, they only reach further than this.
            var googleThrough = legacyGoogle ? _t3CodeAnalytics.GoogleCallsThrough : null;
            // The page shows no Token conversion until this returns, so its cost must be visible.
            var payload = await _runtimeMetrics.MeasureAsync<HeroEstimatesResponse?>("overview.hero", async () =>
            {
                var unified = policy.IsAnyEnabled
                    ? await ReadUnifiedHeroAsync(policy, context.RequestAborted) : null;
                return await OverviewHeroEstimates.BuildAsync(
                    at, matched, seed?.Window ?? cachedFull?.Window, seed?.Capacity ?? cachedFull?.Capacity, lead,
                    _repository.DatabaseDirectory,
                    _claudeAnalytics?.Store, policy.IsEnabled("claude") ? null : _claudeCollector?.GetStatus(),
                    _claudeQuotaSignals, _agStore, _snapshotRevisions, legacyGoogle ? _t3CodeAnalytics.OverviewTurns : OverviewT3.Missing,
                    context.RequestAborted, agSteps: legacyGoogle ? _t3CodeAnalytics.AntigravityLedger.Steps : null,
                    openAiFit: seed?.Fit, googleThrough: googleThrough, unified: unified);
            });
            if (payload is null || !IsFenceUnchanged(fence)
                || !policy.EnabledProviders.SetEquals(ResolveUnifiedForecastRolloutPolicy().EnabledProviders))
                return Results.Conflict(new { error = "scope_changed" });
            return policy.IsAnyEnabled ? Results.Json(payload, UnifiedForecastWireJson.Options) : Results.Json(payload);
        });
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            _ = Task.Run(() => RunOverviewPrewarmAsync(service, stopping));
            _ = Task.Run(() => MonitorOverviewTurnsAsync(service, stopping));
        });
    }

    private async Task<UnifiedHeroColumns> ReadUnifiedHeroAsync(
        UnifiedForecastRolloutPolicy policy, CancellationToken caller)
    {
        var responses = new List<UnifiedForecastWireResponse>();
        foreach (var provider in policy.OrderedEnabledProviders)
        {
            using var metric = _runtimeMetrics.Measure(UnifiedForecastMetricName);
            try { responses.Add(await ReadUnifiedForecastAsync(provider, null, caller)); }
            catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
            catch (Exception) { metric.MarkFailed(); }
        }
        // A true cold start has official-only readings while the first fits run.
        // Let the existing bounded hero follow-ups pick them up as they finish.
        return new(policy, responses, policy.OrderedEnabledProviders.Any(p => _unifiedFeeds[p].LastReadings is null));
    }

    private static readonly TimeSpan OverviewTurnsViewedInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OverviewTurnsIdleInterval = TimeSpan.FromSeconds(60);
    // Following T3's event log costs what T3 has just written, not the 12,000 turns recorded so far.
    private static readonly TimeSpan OverviewTurnsFollowedViewedInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OverviewTurnsFollowedIdleInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OverviewTurnsViewerWindow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OverviewTurnsPollInterval = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _turnsWanted = new(0);
    private TaskCompletionSource _turnsRound = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // What somebody who comes back to the page must not miss.
    private OverviewSource[] OverviewSources() =>
    [
        new(() => _collector.HasPendingChanges, _collector.FlushForegroundChangesAsync),
        // T3 tells nobody that it has written something. Asking costs what it has written since the last time.
        new(() => false, RefreshOverviewTurnsNowAsync)
    ];

    // Done when a round that began after this call is through.
    private Task RefreshOverviewTurnsNowAsync(CancellationToken token)
    {
        if (!_t3CodeAnalytics.FollowsEverySource) return Task.CompletedTask;
        var round = Volatile.Read(ref _turnsRound).Task;
        _turnsWanted.Release();
        return round.WaitAsync(token);
    }

    internal static bool OverviewTurnsRefreshDue(TimeSpan sinceRefreshStarted, bool viewerSeen, bool followed = false)
    {
        if (sinceRefreshStarted < TimeSpan.Zero) return true;
        return sinceRefreshStarted >= (followed
            ? viewerSeen ? OverviewTurnsFollowedViewedInterval : OverviewTurnsFollowedIdleInterval
            : viewerSeen ? OverviewTurnsViewedInterval : OverviewTurnsIdleInterval);
    }

    private async Task MonitorOverviewTurnsAsync(OverviewSnapshotService service, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var started = Environment.TickCount64;
                // One round answers everybody who has asked so far.
                while (_turnsWanted.Wait(0)) { }
                var round = Interlocked.Exchange(ref _turnsRound, new(TaskCreationOptions.RunContinuationsAsynchronously));
                try
                {
                    await _lastTurnsRead;
                    await _t3CodeAnalytics.RefreshOverviewTurnsAsync(_snapshotRevisions, token);
                    _t3CodeAnalytics.KeepLastTurns(_repository.DatabaseDirectory, ending: false);
                    service.Quota.Keep(ending: false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Keep the T3 turn monitor alive across transient local errors.
                }
                finally { round.TrySetResult(); }
                while (!await _turnsWanted.WaitAsync(OverviewTurnsPollInterval, token))
                {
                    var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
                    if (OverviewTurnsRefreshDue(elapsed, service.ViewerSeenWithin(OverviewTurnsViewerWindow),
                            _t3CodeAnalytics.FollowsEverySource))
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private readonly object _currentQuotaGate = new();
    // A cold forecast can check the last lead without waiting on the overview's publication lock.
    private sealed record CurrentQuotaOwner(string Account, string? Plan, long ScopeEpoch);
    private volatile CurrentQuotaOwner? _currentQuotaOwner;
    private (long Read, long Codex, long Scope) _currentQuotaSeen = (0, -1, -1);
    private long _currentQuotaReads;

    // Every overview reads the current windows, and with them who is signed in. Whichever read sees another
    // account first starts a new scope, and the small windows show what it saw.
    private async Task<QuotaAssessment> ReadCurrentQuotaAsync(DateTimeOffset at, CancellationToken token)
    {
        var read = Interlocked.Increment(ref _currentQuotaReads);
        var fence = _snapshotRevisions.Capture();
        var assessment = await _repository.ReadOverviewQuotaAsync(Later(at, DateTimeOffset.UtcNow), token);
        // After the read, or a window stored while it ran would be published as missing.
        var observedAt = Later(at, DateTimeOffset.UtcNow);
        lock (_currentQuotaGate)
        {
            // An earlier read that took longer knows nothing newer.
            if (read < _currentQuotaSeen.Read) return assessment;
            _currentQuotaSeen = (read, fence.InputRevisions.Codex, fence.ScopeEpoch);
            var lead = assessment.Lead;
            if ((lead?.AccountKey ?? lead?.VerifiedPeer?.Account) is { } account)
            {
                var prior = _currentQuotaOwner;
                var changed = prior is not null && (prior.Account != account || prior.Plan != lead?.PlanType);
                if (changed)
                    _snapshotRevisions.Advance(SnapshotSource.None, scopeChanged: true, accountsOf: SnapshotSource.Codex);
                if (prior is null || changed || prior.ScopeEpoch != fence.ScopeEpoch)
                    _currentQuotaOwner = new(account, lead?.PlanType, changed ? _snapshotRevisions.Capture().ScopeEpoch : fence.ScopeEpoch);
            }
        }
        _overviewSnapshots?.PublishCurrentWindows(fence, observedAt, assessment);
        return assessment;
    }

    private async Task RunOverviewPrewarmAsync(OverviewSnapshotService service, CancellationToken token)
    {
        // Looking for a change costs nothing. How soon it is followed is up to the pacing.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        DisplaySeed? previous = null;
        long? quotaReadAt = null, rebuildingSince = null;
        try
        {
            TimeZoneInfo zone;
            try { zone = OverviewQuery.LocalZone(); }
            catch { zone = TimeZoneInfo.Utc; }
            var startup = new OverviewQuery("bootstrap", zone);
            _localBootstrap = startup;
            do
            {
                try
                {
                    var display = Volatile.Read(ref _lastDisplay);
                    var changed = previous != display;
                    previous = display;
                    service.Prewarm(startup, changed);
                    // While a rebuild is put off, the current windows and their owner are still followed. One that is at
                    // work has read them itself, at its beginning: if it takes long, an account that has gone since
                    // would stay the current one until it is through.
                    var fence = _snapshotRevisions.Capture();
                    bool seen;
                    lock (_currentQuotaGate)
                        seen = (_currentQuotaSeen.Codex, _currentQuotaSeen.Scope) == (fence.InputRevisions.Codex, fence.ScopeEpoch);
                    rebuildingSince = service.Rebuilding(startup) ? rebuildingSince ?? Environment.TickCount64 : null;
                    if (seen || Environment.TickCount64 - rebuildingSince is >= 0 and < 2_000
                        || Environment.TickCount64 - quotaReadAt is >= 0 and < 4_000) continue;
                    quotaReadAt = Environment.TickCount64;
                    try { await ReadCurrentQuotaAsync(DateTimeOffset.UtcNow, token); }
                    catch (Exception ex) when (ex is SqliteException or IOException) { }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Never allow a transient prewarm error to terminate account-change monitoring.
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private Task _lastTurnsRead = Task.CompletedTask;

    private async Task<OverviewRead> ReadOverviewAsync(OverviewQuery query, DateTimeOffset at, CancellationToken token)
    {
        await _lastTurnsRead;
        var turns = _t3CodeAnalytics.OverviewTurns;
        // Read after the turns, so the transcript ledger is never older than the turns it deduplicates.
        var agLedger = _t3CodeAnalytics.AntigravityLedger.Ledger;
        bool needLedgers = query.Route != "quota-history";
        bool needQuota = query.Route != "token-flow";
        var noQuota = new OverviewQuota([], []);

        var codexTask = needLedgers
            ? ReadCachedCodexLedgerAsync(at, token)
            : Task.FromResult(_codexLedgerCache?.Ledger ?? OverviewLedger.Missing);
        var claudeTask = needLedgers
            ? ReadCachedClaudeLedgerAsync(at, turns, token)
            : Task.FromResult(_claudeLedgerCache ?? OverviewLedger.Missing);
        var openaiTask = needQuota
            ? ReadSource(() => ReadOpenAiOverviewAsync(at, query.Days, token), noQuota)
            : Task.FromResult(noQuota);
        var anthropicTask = needQuota && OverviewClaudeQuota is { } school
            ? ReadSource(() => school(at, query.Days, token), noQuota)
            : Task.FromResult(noQuota);
        var googleTask = needQuota && OverviewGoogleQuota is { } ag
            ? ReadSource(() => ag(at, query.Days, token), noQuota)
            : Task.FromResult(noQuota);

        // For the range that is drawn, from the start of its first point.
        var gapsTask = needLedgers
            ? ReadSource(() => ReadCodexGapsAsync(at.AddHours(-query.Hours).AddSeconds(-query.BucketSeconds), at, token), null)
            : Task.FromResult<IReadOnlySet<long>?>(null);

        await Task.WhenAll(codexTask, claudeTask, openaiTask, anthropicTask, googleTask, gapsTask);
        var codex = codexTask.Result;
        var claude = claudeTask.Result;
        var openai = openaiTask.Result;
        var anthropic = anthropicTask.Result;
        var google = googleTask.Result;

        var quota = new OverviewQuota([.. openai.Balances, .. anthropic.Balances, .. google.Balances],
            [.. openai.Lines, .. anthropic.Lines, .. google.Lines]) { CodexWindows = openai.CodexWindows };
        // The projection first: it brings the rows of a changed ledger in line with the days it already has.
        var views = _overviewProjection.Build(query, at, codex, claude, turns, quota, googleLedger: agLedger,
            codexGaps: gapsTask.Result);
        // T3 freshness also follows the native Antigravity steps that advance the same T3 revision.
        var t3Through = new[]
        {
            turns.Turns.Where(t => t.At < at).Max(t => t.At),
            agLedger.Usage.Days().LastBefore(at),
            turns.OpenCode.Rows.Where(r => r.At < at).Max(r => (DateTimeOffset?)r.At)
        }.Max();
        return new(views,
            new(codex.Usage.Days().Last, new[] { claude.Usage.Days().Last,
                claude.DeepSeek.Max(r => (DateTimeOffset?)r.At) }.Max(),
                t3Through, google.RecordedThrough))
        {
            QuickLook = query.Route == "bootstrap" ? QuickLookProjector.Build(quota,
                views.Deepseek.Usage.FirstOrDefault(period => period.Period == "today"), at, query.Zone,
                Later(at, DateTimeOffset.UtcNow)) : null,
            Quota = needQuota ? QuotaFigures.Read(quota, Later(at, DateTimeOffset.UtcNow)) : null
        };

        static async Task<T> ReadSource<T>(Func<Task<T>> read, T missing)
        {
            try { return await read(); }
            catch (Exception ex) when (ex is SqliteException { SqliteErrorCode: 1 or 14 } or FileNotFoundException
                or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                return missing;
            }
        }
    }

    private sealed record CodexGaps(long Usage, DateTimeOffset From, IReadOnlySet<long> Seconds);
    private volatile CodexGaps? _codexGaps;

    // Where the chain of Codex began again. That only matters between two uses, so it is read when there was another use.
    private async Task<IReadOnlySet<long>?> ReadCodexGapsAsync(DateTimeOffset from, DateTimeOffset at, CancellationToken token)
    {
        var usage = _repository.OverviewUsageRevision;
        if (_codexGaps is { } kept && kept.Usage == usage && kept.From <= from) return kept.Seconds;
        var seconds = await _repository.ReadTokenFlowSourceGapsAsync(from, at, token);
        _codexGaps = new(usage, from, seconds);
        return seconds;
    }

    private async Task<OverviewLedger> ReadCachedCodexLedgerAsync(DateTimeOffset at, CancellationToken token)
    {
        if (await KeptAsync() is { } known) return known;
        await _codexLedgerGate.WaitAsync(token);
        try
        {
            if (await KeptAsync() is { } meanwhile) return meanwhile;
            var usage = _repository.OverviewUsageRevision;
            bool warm = _collector.WarmIndexCompletion.IsCompletedSuccessfully;
            var basis = _codexLedgerCache;
            var sessions = basis is { Ledger.CanReplaceSessions: true } && basis.SameWindow(warm, at)
                ? _repository.ChangedOverviewSessions(basis.Usage, usage)
                : null;
            // A partial read cannot extend how far the other sessions were loaded.
            var through = sessions is null ? at.AddDays(1) : basis!.Through;
            OverviewLedger codex;
            try
            {
                codex = await _repository.ReadOverviewCodexAsync(at, token, through, basis?.Ledger, sessions, usage);
            }
            catch (Exception ex) when (ex is SqliteException { SqliteErrorCode: 1 or 14 } or FileNotFoundException
                or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                return OverviewLedger.Missing;
            }
            if (warm) codex = codex with { Complete = true };
            // The conversations that were not read again still name their models as at the later clock.
            _codexLedgerCache = new(usage, warm, sessions is null || at > basis!.At ? at : basis.At, through, codex);
            return codex;
        }
        finally { _codexLedgerGate.Release(); }

        async Task<OverviewLedger?> KeptAsync()
        {
            if (_codexLedgerCache is not { Ledger.End: { } end } kept
                || !kept.Covers(_repository.OverviewUsageRevision, _collector.WarmIndexCompletion.IsCompletedSuccessfully, at)) return null;
            using var reuse = _runtimeMetrics.Measure("overview.usage.codex.reused");
            try { return await _repository.StillHasAsync(end, token) ? kept.Ledger : null; }
            catch (Exception ex) when (ex is SqliteException { SqliteErrorCode: 1 or 14 } or FileNotFoundException
                or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                // A file that cannot be opened says nothing against what was read from it.
                return kept.Ledger;
            }
        }
    }

    private async Task<OverviewLedger> ReadCachedClaudeLedgerAsync(DateTimeOffset at, OverviewT3 turns, CancellationToken token)
    {
        await _claudeLedgerGate.WaitAsync(token);
        try
        {
            return _claudeLedgerCache = await _t3CodeAnalytics.ReadClaudePassAsync(
                at.AddDays(1), _runtimeMetrics, token, turns);
        }
        catch (Exception ex) when (ex is SqliteException { SqliteErrorCode: 1 or 14 } or FileNotFoundException
            or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // Report this miss, but keep the last successful ledger for quota-history.
            return OverviewLedger.Missing;
        }
        finally { _claudeLedgerGate.Release(); }
    }

    private async Task CloseClaudeLedgerAsync()
    {
        await _claudeLedgerGate.WaitAsync();
        try
        {
            _claudeLedgerCache = null;
            _t3CodeAnalytics.CloseClaudePass();
            if (_claudePage is { } page) await page.CloseAsync();
        }
        finally { _claudeLedgerGate.Release(); }
    }

    // A model quote requires a matching calibration. The official pool
    // percentage does not. Preserve the existing model rows, with no Token
    // estimates, and never expose the account or borrow a witness's time.
    internal static OverviewBalance[] NativeOpenAiBalances(QuotaWindowStatus? lead, DateTimeOffset at)
    {
        var rows = OverviewUsageProjector.MissingBalances("openai");
        if (lead is not { IsStale: false, IsLastGood: false, HasConflict: false,
                Source: QuotaSources.CodexAppServerV2 or QuotaSources.CodexLocalJsonl,
                WindowName: "primary" or "secondary", UsedPercent: >= 0 and <= 100, ResetsAt: { } reset }
            || reset <= at || lead.ObservedAt > at || lead.FetchedAt > at) return rows;

        // The repository supplies VerifiedPeer only after an exact match on
        // window, duration, plan, percentage and reset across the two sources.
        var peer = lead.AccountKey is null ? lead.VerifiedPeer : null;
        var owner = lead.AccountKey ?? peer?.Account;
        if (string.IsNullOrWhiteSpace(owner) || owner == "local" || peer?.At > lead.ObservedAt) return rows;
        var until = (peer?.At ?? lead.ObservedAt) + QuotaForecastV2Service.ReadingLifetime;
        if (until <= at) return rows;
        for (var i = 0; i < rows.Length; ++i)
        {
            rows[i] = rows[i] with
            {
                ScopeKey = "current", PoolKey = lead.WindowName, ObservedAt = lead.ObservedAt, ResetAt = reset,
                UsedPercent = lead.UsedPercent, RemainingPercent = 100 - lead.UsedPercent, Basis = "native",
                State = "active", ValidUntil = reset < until ? reset : until, Reasons = ["estimate_unavailable"]
            };
        }
        return rows;
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private async Task<OverviewQuota> ReadOpenAiOverviewAsync(DateTimeOffset at, int days, CancellationToken token)
    {
        // The ledgers read before this take seconds, and Codex stores a reading every few seconds while
        // it works. The balance has its own, later clock: measured against the start of the calculation
        // the newest reading would be one from the future, and every second packet came without a balance.
        var assessment = await ReadCurrentQuotaAsync(at, token);
        var lead = assessment.Lead;
        var seed = Volatile.Read(ref _lastDisplay);
        var full = FindForecast(_repository.ForecastInputRevision);
        var now = Later(at, DateTimeOffset.UtcNow);
        // The normal calibration worker owns the full read. A cold overview
        // never queues behind it, and never borrows another account's seed.
        var matched = seed is null || lead?.ObservedAt > now ? null : MatchCapacityPreview(seed, lead, now);
        var balances = matched is null ? NativeOpenAiBalances(lead, now)
            : OverviewUsageProjector.MissingBalances("openai");
        if (matched is not null)
        {
            var window = matched.Window;
            var expires = new[] { window.ResetsAt, matched.MatchedResetAt,
                window.ObservedAt + QuotaForecastV2Service.ReadingLifetime,
                matched.VerifiedPeerAt + QuotaForecastV2Service.ReadingLifetime }.Min();
            for (int i = 0; i < balances.Length; ++i)
            {
                var model = balances[i].Model;
                var row = matched.Capacity.Models.FirstOrDefault(m => m.ModelId == model);
                if (row?.Metered is null && row?.HistoryMix is null) continue;
                var fullTokens = row.Metered?.FullTokens ?? Count(row.HistoryMix!.FullTokens.Value);
                var remaining = row.Metered?.RemainingTokens ?? Count(row.HistoryMix!.RemainingTokens.Value);
                balances[i] = new("openai", "current", null, window.WindowName, model, window.ObservedAt,
                    window.ResetsAt, window.UsedPercent, window.RemainingPercent, fullTokens, remaining, [],
                    "active", full?.GeneratedAt == matched.GeneratedAt ? "full" : "preview", expires,
                    fullTokens is null || remaining is null ? ["overflow"] : []);
            }
        }

        // Use the same cutoff for the readings and their reset witnesses. A later
        // login in the same series must not confirm a reset for this snapshot.
        var history = await _repository.GetQuotaHistoryWithAccountsAsync(days, at, token);
        return new(balances, OpenAiLines(history, at.AddDays(-days), at)) { CodexWindows = assessment.Windows };

        static long? Count(decimal value) => value is >= 0 and <= OverviewUsageProjector.MaxSafe
            ? (long)decimal.Round(value, MidpointRounding.AwayFromZero) : null;
    }

    internal static OverviewLine[] OpenAiLines(QuotaHistorySnapshot history, DateTimeOffset from, DateTimeOffset to)
    {
        // A slice can contain only an omitted reset. Match sampled accounts before clipping
        // and before shortening the series key. An event alone cannot introduce a series.
        ILookup<(string, string), QuotaResetEvent>? resets = null;
        // Unscoped runs (SeriesKey == null) carry no attributed ResetTimes; keep them out of the
        // legacy overview line so local resets and continuity stay intact.
        var accounts = history.AccountRuns is { Count: > 0 } runs
            ? runs.Where(r => r.SeriesKey is not null).ToLookup(r => (r.SeriesKey!, r.WindowName)) : null;
        var eventsByTime = history.ResetEvents;
        if (history.AccountRuns?.Any(r => r.AdditionalResets is not null) == true)
            eventsByTime = eventsByTime.Concat(history.AccountRuns.SelectMany(r => r.AdditionalResets ?? []))
                .OrderBy(e => e.ObservedAt).ToArray();
        var lines = new List<OverviewLine>();
        var groups = history.Points.Where(p => p.SampledSince.HasValue || p.ObservedAt >= from && p.ObservedAt < to)
            .GroupBy(p => (SeriesKey: p.SeriesKey ?? string.Empty, p.WindowName))
            .OrderBy(g => g.Key.SeriesKey, StringComparer.Ordinal)
            .ThenBy(g => g.Key.WindowName, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var sampled = group.First().SampledSince.HasValue;
            var points = sampled ? SampledPoints(group) : group.Select(p =>
                new OverviewPoint(p.ObservedAt, p.UsedPercent, p.ResetsAt, p.BreakBefore ? "gap" : null)).ToArray();
            if (points.Length == 0) continue;
            var owners = accounts?[group.Key].OrderBy(r => r.From).ToArray();
            if (owners is { Length: > 0 }) ApplyAccountRuns(points, owners);
            var minutes = group.LastOrDefault(p => p.WindowMinutes > 0 && p.ObservedAt >= from && p.ObservedAt < to)?.WindowMinutes;
            lines.Add(new("openai", StableSeriesScope(group.Key.SeriesKey), group.Key.WindowName, points, [])
            {
                ResetsFromHistory = sampled || owners is { Length: > 0 },
                Pool = new(WindowSeconds: minutes * 60)
            });
        }
        return [.. lines];

        // Ownership can change without a change of series, even within a
        // minute. Keep the readings (including restored ones) but never use
        // the preceding login's high-water mark to infer a refill.
        static void ApplyAccountRuns(OverviewPoint[] points, QuotaHistoryAccountRun[] owners)
        {
            // Scan from the right: only the tail carries continuity evidence.
            // When we split a run its left half needs its own tail.
            DateTimeOffset? since = null;
            var index = owners.Length - 1;
            var lastReset = -1;
            QuotaHistoryAccountRun? next = null;
            for (var i = points.Length - 1; i >= 0; i--)
            {
                var point = points[i];
                since = point.ContinuousSince ?? since;
                if (since > point.At) since = null;
                var right = index;
                while (index >= 0 && point.At < owners[index].From) index--;
                var owner = index >= 0 && point.At <= owners[index].Through ? owners[index] : null;
                bool split = i + 1 < points.Length && (index != right || !ReferenceEquals(owner, next));
                if (split) points[i + 1] = points[i + 1] with { Gap = "gap" };

                var start = split ? since : point.ContinuousSince;
                if (owner is not null && start < owner.From) start = owner.From;
                if (start == point.At) start = null;
                bool reset = false;
                if (owner is not null)
                {
                    if (!ReferenceEquals(owner, next)) lastReset = owner.ResetTimes.Count - 1;
                    while (lastReset >= 0 && owner.ResetTimes[lastReset] > point.At) lastReset--;
                    reset = lastReset >= 0 && owner.ResetTimes[lastReset] == point.At;
                }
                if (reset != point.Reset || start != point.ContinuousSince)
                    points[i] = point with { Reset = reset, ContinuousSince = start };
                if (point.Gap == "gap") since = null;
                next = owner;
            }
        }

        OverviewPoint[] SampledPoints(IGrouping<(string SeriesKey, string WindowName), QuotaHistoryPoint> group)
        {
            var first = group.First();
            if (first.ObservedAt >= to || group.Last().ObservedAt < from) return [];
            var events = first.SeriesKey is not null && eventsByTime.Count != 0
                ? (resets ??= eventsByTime.Where(r => r.SeriesKey is not null && r.ObservedAt >= from && r.ObservedAt < to)
                    .ToLookup(r => (r.SeriesKey!, r.WindowName)))[group.Key]
                : [];
            using var cursor = events.GetEnumerator();
            QuotaResetEvent? NextReset() => cursor.MoveNext() ? cursor.Current : null;
            var reset = NextReset();
            // Trim just the two edges of the ordered group. The first point beyond the
            // right edge may still bracket a visible reset.
            int length = group.Count(), start = 0, end = length;
            while (start < end && group.ElementAt(start).ObservedAt < from) start++;
            while (end > start && group.ElementAt(end - 1).ObservedAt >= to) end--;
            var kept = end - start;
            var points = new OverviewPoint[kept];
            var count = 0;
            for (var i = start; i < length; i++)
            {
                var p = group.ElementAt(i);
                // Both inputs are chronological and sampling keeps the endpoints. Only restore
                // events between retained readings. The event carries no next reset deadline.
                while (reset is not null && reset.ObservedAt < p.ObservedAt)
                {
                    if (reset.ObservedAt > first.ObservedAt)
                    {
                        // Grow only on the first omission. An ordinary line needs just its output array.
                        if (points.Length == kept) Array.Resize(ref points, kept + events.Count());
                        points[count++] = new(reset.ObservedAt, reset.AfterUsedPercent, null, null) { Reset = true };
                    }
                    reset = NextReset();
                }
                if (i == end) break;
                var marked = reset?.ObservedAt == p.ObservedAt;
                if (marked) reset = NextReset();
                points[count++] = new(p.ObservedAt, p.UsedPercent, p.ResetsAt, p.BreakBefore ? "gap" : null)
                {
                    ContinuousSince = i == end - 1 ? p.CoverageAtEnd : p.ContinuousSince,
                    Reset = p.SeriesKey is null ? p.LocalReset : marked
                };
            }
            Array.Resize(ref points, count);
            return points;
        }

        static string StableSeriesScope(string seriesKey)
        {
            var trimmed = seriesKey.Trim();
            if (trimmed.Length == 0) return "legacy";
            return trimmed.Length <= 16 ? trimmed : trimmed[..16];
        }
    }
}
