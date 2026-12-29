using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;
using static TokenScope.Core.ClaudeCode.ClaudeQuotaScopes;

namespace TokenScope.Core.ClaudeCode;

internal sealed class ClaudeSchemeBService(ISnapshotRevisionTracker tracker,
    Func<DateTimeOffset, CancellationToken, Task<ClaudeSchemeBSnapshot>> build,
    CancellationToken stopping, TimeProvider? clock = null)
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private ClaudeSchemeBSnapshot? _last;
    private Task<ClaudeSchemeBSnapshot>? _flight;

    internal async Task<ClaudeSchemeBSnapshot> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            Task<ClaudeSchemeBSnapshot> task;
            lock (_gate)
            {
                var now = _clock.GetUtcNow();
                var current = tracker.Capture();
                if (_last is { } last && SameScope(last, current) && !(last.ValidUntil <= now)
                    && last.InputRevisions == current.InputRevisions && now - last.AsOf < TimeSpan.FromSeconds(1))
                    return last;
                task = _flight ??= Task.Run(BuildAsync);
            }
            var value = await task.WaitAsync(token);
            // A limit may run out while the answer is built. It names its own time. Building anew
            // would keep every other reading from the page.
            if (SameScope(value, tracker.Capture())) return value;
        }
    }

    private static bool SameScope(ClaudeSchemeBSnapshot value, SnapshotFence fence) =>
        value.BootId == fence.BootId && value.ScopeEpoch == fence.ScopeEpoch;

    private async Task<ClaudeSchemeBSnapshot> BuildAsync()
    {
        try
        {
            while (true)
            {
                stopping.ThrowIfCancellationRequested();
                var fence = tracker.Capture();
                var at = DateTimeOffset.FromUnixTimeMilliseconds(_clock.GetUtcNow().ToUnixTimeMilliseconds());
                ClaudeSchemeBSnapshot result;
                try { result = await build(at, stopping); }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
                {
                    var old = _last;
                    // The last answer still names what was read and until when each limit counted as current.
                    var basis = old is not null && SameScope(old, fence) ? old : Empty(at, "source_unavailable");
                    result = basis with { RefreshState = "failed", RefreshPending = false,
                        Reasons = [.. basis.Reasons.Append("refresh_failed").Distinct()] };
                }

                lock (_gate)
                {
                    var follow = false;
                    if (result.RefreshState == "failed" && result.SnapshotSeq != 0)
                        fence = fence with { InputRevisions = result.InputRevisions };
                    if (!tracker.TryPublish("claude/scheme-b", fence, (seq, pending) =>
                    {
                        follow = pending && result.RefreshState != "failed";
                        _last = result with
                        {
                            BootId = fence.BootId, ScopeEpoch = fence.ScopeEpoch, SnapshotSeq = seq,
                            InputRevisions = fence.InputRevisions,
                            RefreshPending = follow || result.RefreshPending,
                            RefreshState = pending && result.RefreshState != "failed" ? "refreshing" : result.RefreshState
                        };
                    })) continue;
                    _flight = follow && !stopping.IsCancellationRequested ? Task.Run(BuildAsync) : null;
                    return _last!;
                }
            }
        }
        catch
        {
            lock (_gate) _flight = null;
            throw;
        }
    }

    private static ClaudeSchemeBSnapshot Empty(DateTimeOffset at, string gap) =>
        new("", 0, 0, default, at, null, "unavailable", "ready", false, [gap],
            [ClaudeSchemeBAccount.Missing("school", "missing_account"), ClaudeSchemeBAccount.Missing("personal", "missing_account")],
            null, null);

    internal static string CreateReadOnlyConnectionString(string databasePath) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();

    internal static void ClearIdleConnectionPool(string databasePath)
    {
        using var poolMarker = new SqliteConnection(CreateReadOnlyConnectionString(databasePath));
        SqliteConnection.ClearPool(poolMarker);
    }

    internal static async Task<ClaudeSchemeBSnapshot> ProjectAsync(ClaudeCodeStore? ledger,
        ClaudeCodeCollectorStatus? native, ClaudeQuotaSignalCollector? signals, DateTimeOffset at,
        CancellationToken token, int? overviewDays = null, bool includeHistory = true)
    {
        var index = signals?.Store.CapturePools();
        var status = signals?.GetStatus();
        var path = ledger?.DatabasePath ?? signals?.Store.DatabasePath;
        if (path is null || !File.Exists(path)) return Empty(at, "source_unavailable");
        var waiting = signals is not null && status?.LastPassAt is null || native is { LastScanAt: null };
        var live = status is { State: "watching", LastPassAt: not null, LastError: null }
            && status.Logs.All(log => log.CaughtUp);
        // B1: When the native watcher is actively watching with zero pending backlog,
        // every root is "ok" or "missing" (LogsRead), and LastScanAt is within one 60s idle poll cadence (<= 75s),
        // treat the ledger as caught up through `at`. Older scans (> 75s) keep LastScanAt so lagging
        // flow buckets stay null + collector_lag and are never filled with zero.
        var caughtUp = native is { LogsRead: true, Attribution: not { Pending: > 0 } };
        var withinIdleCadence = caughtUp && native!.LastScanAt is { } scanAt && at - scanAt <= TimeSpan.FromSeconds(75);
        var through = !caughtUp ? null
            : withinIdleCadence && native!.LastScanAt < at ? at
            : native!.LastScanAt;
        await using var db = new SqliteConnection(CreateReadOnlyConnectionString(path));
        await db.OpenAsync(token);
        await SqliteSession.ConfigureReadOnlyAsync(db, token);
        await using var tx = db.BeginTransaction(deferred: true);
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        var tables = new HashSet<string>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) tables.Add(reader.GetString(0));
        var labels = new Dictionary<string, string>();
        if (tables.Contains("cc_meta"))
        {
            command.CommandText = "SELECT value FROM cc_meta WHERE key=$key;";
            command.Parameters.AddWithValue("$key", "setting." + ClaudeCodeAnalyticsService.DesktopAccountLabelsKey);
            labels = ClaudeQuotaSignalStore.ParseLabels(await command.ExecuteScalarAsync(token) as string);
        }
        var resolver = new ClaudeAccountAliasResolver(index?.Bindings, labels);
        var school = resolver.Resolve("school");
        var personal = resolver.Resolve("personal");
        var withLedger = overviewDays is null && tables.Contains("cc_write_evidence_v1")
            && tables.Contains("cc_message_attribution");
        // From here on every question about the messages is answered as of a moment ago, see ClaudeSideLedger.
        var side = (withLedger && ledger is not null ? await ledger.Side.ReadAsync(token) : ClaudeSideRows.Empty).Between(at.AddHours(-48), at);
        var rest = withLedger ? await ClaudeCodeStore.ReadSchemeBRestAsync(db, tx, at,
            school.Account16, personal.Account16, through >= at, token, side)
            : new ClaudeCodeStore.SchemeBRest(null, null, ["ledger_unavailable"], []);
        var limit = overviewDays.HasValue ? 50_000 : 2000;
        // The hero calibration never consumes chart history.
        var historyByAccount = includeHistory && tables.Contains("cc_quota_readings") && index?.Bindings is not null
            ? await signals!.Store.ReadHistoryAsync(db, tx, school.Account10, personal.Account10,
                at.AddDays(-(overviewDays ?? 1)), at, limit + 1, index.Decisions, token)
            : null;
        var accounts = new[] { await AccountAsync("school", school), await AccountAsync("personal", personal) };
        await tx.CommitAsync(token);
        var reasons = accounts.SelectMany(x => x.Reasons).Concat(rest.Reasons).Distinct().ToArray();
        var available = rest.Unassigned.HasValue || rest.Other.HasValue
            || accounts.Any(x => x.Pools.Length != 0 || x.Exact48h.HasValue || x.History.Length != 0);
        var expires = accounts.SelectMany(x => x.Pools).Min(Expires);
        return new("", 0, 0, default, at, expires, !available ? "unavailable" : reasons.Length == 0 ? "complete" : "partial",
            waiting ? "refreshing" : "ready", waiting, reasons, accounts, rest.Unassigned, rest.Other) { Labels = labels, Verdicts = index?.Number ?? 0 };

        async Task<ClaudeSchemeBAccount> AccountAsync(string slot, ClaudeAccountSelection account)
        {
            if (account.Account64 is not { } full || index?.Bindings is not { } bindings)
                return ClaudeSchemeBAccount.Missing(slot, account.Gap ?? "missing_account");
            var identity = bindings.ForScope(full);
            var instances = bindings.Logins.Where(x => x.AccountKey == account.Account10)
                .OrderBy(x => x.Instance, StringComparer.Ordinal);
            var scope = Opaque(new { full, identity.OrgKey, identity.Plan, identity.Tier, instances });
            var usage = withLedger ? await ClaudeCodeStore.ReadSchemeBUsageAsync(db, tx, at, account.Account16!,
                through, rest.Invalid, token, side: side) : new ClaudeCodeStore.SchemeBUsage([], [], null, false, ["ledger_unavailable"]);
            HashSet<string> gaps = [.. usage.Reasons];
            if (!live) gaps.Add("collector_lag");
            var group = index.Accounts.SingleOrDefault(x => x.Matches(full));
            var pools = (group?.Pools ?? []).Select(raw =>
                ProjectPool(scope, ClaudeCapacityResponse.Measure(raw, live ? identity : null, at), usage.Unsplit)).ToArray();
            var bottlenecks = Bottlenecks(pools);
            if (bottlenecks.Any(x => x.Gap is not null)) gaps.Add("pool_unavailable");
            IReadOnlyList<ClaudeHistoryReading> rows = account.Account10 is { } key && historyByAccount is not null
                ? historyByAccount[key] : [];
            var history = History(rows, scope, identity, limit);
            if (includeHistory && history.Length == 0) gaps.Add("no_history");
            if (rows.Count > limit) gaps.Add("history_truncated");
            return new(slot, account.Account16, scope, gaps.Count == 0 ? "ready" : "partial", gaps.ToArray(),
                pools, bottlenecks, history, rows.Count > limit, usage.Flow, usage.Models, usage.Exact)
                { Owner = Owner(slot, full, identity), Handle = identity.AccountKey, Partial48h = native is not { LogsRead: true } };
        }
    }

    // A label can select the history of an offline account. Only a verified login owns a current slot.
    private static ClaudeSchemeBOwner? Owner(string slot, string account, ClaudeAccountIdentityMap identity) =>
        identity.Status == "verified" ? new(slot, account, identity.OrgKey, identity.Plan, identity.Tier) : null;

    /// <summary>The accounts signed in now, by the names they had in an earlier answer.</summary>
    internal static HashSet<ClaudeSchemeBOwner> Owners(ClaudeQuotaSignalStore.NativeBindings? bindings, IReadOnlyDictionary<string, string> labels)
    {
        if (bindings is null) return [];
        var resolver = new ClaudeAccountAliasResolver(bindings, labels);
        HashSet<ClaudeSchemeBOwner> owners = [];
        foreach (var slot in new[] { "school", "personal" })
            if (resolver.Resolve(slot).Account64 is { } account && Owner(slot, account, bindings.ForScope(account)) is { } owner)
                owners.Add(owner);
        return owners;
    }

    private static string Opaque(object value) => ClaudeQuotaSignalKeys.Digest(JsonSerializer.Serialize(value))[..24];

    private static string PoolKey(string accountScope, string scope, string window) =>
        Opaque(new[] { accountScope, scope, scope is FiveHour or WeeklyAll ? scope : window });

    internal static DateTimeOffset? Expires(ClaudeSchemeBPool pool) =>
        pool.State != "active" ? null :
        pool.ResetAt is { } reset && reset < pool.ObservedAt.AddMinutes(15)
            ? reset : pool.ObservedAt.AddMinutes(15);

    internal static ClaudeSchemeBPool ProjectPool(string scope, ClaudeNativePool pool, bool unsplit)
    {
        var active = pool.CapacityState == "active";
        return new(PoolKey(scope, pool.LimitScope, pool.WindowKey), pool.LimitScope, pool.ScopeModel, pool.Source,
            pool.ObservedAt, pool.ResetsAt, pool.CapacityState != "conflict" && pool.Percent is >= 0 and <= 100 ? pool.Percent : null,
            active ? pool.FullPercent : null, active ? pool.RemainingPercent : null, pool.CapacityState,
            [.. pool.Held is { } held ? [held.Reason] : Array.Empty<string>(), "unproven_transition", "missing_subscription_weights",
                .. unsplit ? ["unsplit_write"] : Array.Empty<string>()]);
    }

    internal static ClaudeSchemeBReading[] History(IReadOnlyList<ClaudeHistoryReading> newest, string scope,
        ClaudeAccountIdentityMap identity, int limit)
    {
        // A day has thousands of readings and a handful of pools.
        var segments = new Dictionary<(string?, string?, string?), string>();
        var pools = new Dictionary<(string, string, string), string>();
        var rows = new ClaudeSchemeBReading[newest.Count];
        for (var n = 0; n < rows.Length; n++)
        {
            var r = newest[n];
            var same = r.OrgHash == identity.OrgKey && (r.PlanType is null || r.PlanType == identity.Plan)
                && (r.RateLimitTier is null || r.RateLimitTier == identity.Tier);
            var segment = scope;
            if (!same && !segments.TryGetValue((r.OrgHash, r.PlanType, r.RateLimitTier), out segment!))
                segments.Add((r.OrgHash, r.PlanType, r.RateLimitTier),
                    segment = Opaque(new { scope, r.OrgHash, r.PlanType, r.RateLimitTier }));
            if (!pools.TryGetValue((segment, r.LimitScope, r.WindowKey), out var pool))
                pools.Add((segment, r.LimitScope, r.WindowKey), pool = PoolKey(segment, r.LimitScope, r.WindowKey));
            var value = r.UsedPercent is >= 0 and <= 100 ? r.UsedPercent : null;
            var state = r.Quarantined ? "conflict" : r.IsActive == false ? "inactive"
                : value is null ? "missing_percent" : "observed";
            rows[n] = new(pool, r.LimitScope, r.Source, r.ObservedAt, r.ResetsAt, r.Quarantined ? null : value, state);
        }
        // One source contradicts itself when it reports two values of a pool at one moment. Readings of a
        // moment stand together.
        var conflicts = new bool[rows.Length];
        for (int start = 0, end; start < rows.Length; start = end)
        {
            for (end = start + 1; end < rows.Length && rows[end].ObservedAt == rows[start].ObservedAt; end++) { }
            if (end - start == 1) continue;
            foreach (var pool in Enumerable.Range(start, end - start).GroupBy(n => (rows[n].PoolKey, rows[n].Source)))
                if (pool.Select(n => (rows[n].ResetAt, rows[n].UsedPercent, rows[n].State)).Distinct().Skip(1).Any())
                    foreach (var n in pool) conflicts[n] = true;
        }
        var shown = new ClaudeSchemeBReading[Math.Min(rows.Length, limit)];
        for (var n = 0; n < shown.Length; n++)
            shown[^(n + 1)] = conflicts[n] ? rows[n] with { State = "conflict", UsedPercent = null } : rows[n];
        return shown;
    }

    private static readonly string[] Families = ["opus", "sonnet", "fable", "haiku"];

    internal static ClaudeBottleneck[] Bottlenecks(ClaudeSchemeBPool[] pools)
    {
        // B2 Coordinator Ruling:
        // 1. Inactive pools (`state == "inactive"`, e.g. Organization weekly_all with is_active=false)
        //    are NOT active bottlenecks for model families; they stay visible in `pools[]`.
        // 2. Surface-only pools (`weekly_oauth_apps`, `weekly_cowork`) do not constrain
        //    general model families and are excluded from family bottleneck computation.
        static bool IsSurfacePool(ClaudeSchemeBPool pool) =>
            string.Equals(pool.Scope, "weekly_oauth_apps", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pool.Scope, "weekly_cowork", StringComparison.OrdinalIgnoreCase);

        static string? Family(ClaudeSchemeBPool pool) => pool.Scope switch
        {
            FiveHour or WeeklyAll => "*",
            WeeklyOpus => "opus",
            WeeklySonnet => "sonnet",
            WeeklyScoped => Families.FirstOrDefault(f => pool.Model?.Contains(f, StringComparison.OrdinalIgnoreCase) == true),
            _ => null
        };

        // A reading that only grew old, or whose window has ended since, still tells what was left at its time.
        static double? Left(ClaudeSchemeBPool pool) => pool.RemainingPercent
            ?? (pool is { State: "stale" or "reset_pending", UsedPercent: { } used } ? (double)(100m - (decimal)used) : null);

        var activeModelPools = pools
            .Where(p => !IsSurfacePool(p) && !string.Equals(p.State, "inactive", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var hasWeeklyAll = pools.Any(p => p.Scope == WeeklyAll);
        var weeklyAllInactive = hasWeeklyAll && pools.Where(p => p.Scope == WeeklyAll)
            .All(p => string.Equals(p.State, "inactive", StringComparison.OrdinalIgnoreCase));

        var constraints = activeModelPools.Select(pool => (Pool: pool, Family: Family(pool))).ToArray();
        return Families.Select(family =>
        {
            var applicable = constraints.Where(x => x.Family == "*" || x.Family == family).Select(x => x.Pool).ToArray();
            var keys = applicable.Select(p => p.PoolKey).ToArray();
            var hasRequiredWeekly = weeklyAllInactive || applicable.Any(p => p.Scope == WeeklyAll);
            if (!applicable.Any(p => p.Scope == FiveHour) || !hasRequiredWeekly
                || constraints.Any(x => x.Family is null) || applicable.Any(p => Left(p) is null))
                return new ClaudeBottleneck(family, keys, [], null, "pool_unavailable");
            var remaining = applicable.Min(Left);
            var limiting = applicable.Where(p => Left(p) == remaining).Select(p => p.PoolKey).ToArray();
            return applicable.All(p => p.RemainingPercent.HasValue)
                ? new ClaudeBottleneck(family, keys, limiting, remaining, null)
                : new ClaudeBottleneck(family, keys, limiting, null, "stale") { LastRemainingPercent = remaining };
        }).ToArray();
    }
}
