using System.Text.Json.Serialization;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode;

// The two API views share the exact same resolved observations. No user
// ledger, budget, journal or learned conversion enters the meter.
internal abstract record ClaudeCapacityResponse(DateTimeOffset GeneratedAt)
{
    internal const string Method = "claude.capacity.v1";
    public int SchemaVersion => 3;
    public string Provider => "claude";
    public string MethodVersion => Method;
    public DateTimeOffset RecordedThrough => GeneratedAt;
    public string Mode => "as_of";

    // The end of a round is rounded, so a new one can seem to last a little longer than it does.
    private static readonly TimeSpan LengthTolerance = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Claude sends is_active=false with every pool that does not limit at the moment, also when 89% of it are used. Only
    /// one that nobody has used is out of effect. The page has the same rule.
    /// </summary>
    internal static bool Off(bool? active, double? percent) => active == false && !(percent > 0);

    /// <summary>Claude reports up to 103% of a pool that is used up. That is a reading, and nothing is left.</summary>
    internal static bool Overdrawn(ClaudeNativePool pool) => pool.Percent is > 100 and < double.PositiveInfinity;

    internal static ClaudeNativePool Measure(ClaudeNativePool pool, ClaudeAccountIdentityMap? account,
        DateTimeOffset now)
    {
        if (Overdrawn(pool)) pool = pool with { Percent = 100 };
        var off = Off(pool.IsActive, pool.Percent);
        var state = pool.ResetsAt <= now ? "expired"
            : off ? "inactive"
            : pool.Percent is null ? "missing_percent"
            : pool.ResetsAt is null ? "no_reset" : "observed";
        ClaudeNativePool Missing(string reason, string detail, double? full = null) =>
            pool with { State = state, CapacityState = reason, CapacityDetail = detail,
                FullPercent = full, RemainingPercent = null };

        if (account?.Status != "verified") return Missing("unverified", "账户或组织待核对");
        if (pool.CapacityState == "conflict") return Missing("conflict", "同刻读数不一致");
        if (off) return Missing("inactive", "此池未生效");
        // The official usage snapshot can explicitly report a fresh, active,
        // unused pool before its first debit establishes a reset clock.
        var unused = pool is { Source: ClaudeQuotaSources.ClaudeConfigCache, IsActive: true,
            LimitScope: ClaudeQuotaScopes.FiveHour or ClaudeQuotaScopes.WeeklyAll,
            Percent: 0, ResetsAt: null, Rejected: false, WindowStatus: not "rejected" };
        if (pool.ResetsAt is null && !unused) return Missing("no_reset", "未报告重置时间");
        var duration = pool.LimitScope == ClaudeQuotaScopes.FiveHour ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7);
        if (pool.ObservedAt > now + QuotaFigure.ClockTolerance || pool.ResetsAt <= pool.ObservedAt
            || pool.ResetsAt - pool.ObservedAt > duration + LengthTolerance)
            return Missing("invalid_window", "读数不在本轮内");
        // Whose it is has been confirmed above. Only the plan it was read under is open.
        if (!pool.PlanConfirmed || string.IsNullOrWhiteSpace(account.Plan) || string.IsNullOrWhiteSpace(account.Tier))
            return Missing("plan_unverified", "账户已确认，套餐或档位待核对");
        if (pool.IsActive is null && pool.Source == ClaudeQuotaSources.ClaudeConfigCache
            && pool.WindowKey.StartsWith("limit:", StringComparison.Ordinal))
            return Missing("unknown_state", "未报告此池是否生效");
        // Historical balances need the same identity and evidence as live ones.
        if ((pool.Rejected || pool.WindowStatus == "rejected") && pool.Percent < 100)
            return Missing("conflict", "请求被拒，无法确认剩余比例");
        if (pool.ResetsAt <= now) return Missing("reset_pending", pool.Held?.Detail ?? "已重置，等待新一轮读数");
        // A newer reading with another reset time says that this one is probably over. It stays
        // on screen as the last one, with the reason why the newer one is not used yet.
        if (now - pool.ObservedAt >= TimeSpan.FromMinutes(15) || pool.Held?.Doubts == true)
            return Missing("stale", pool.Held?.Detail ?? "当前余量待更新");
        if (pool.Percent is not (>= 0 and <= 100))
            return Missing("missing_percent", pool.Percent is null ? "未报告已用比例" : "已用比例超出范围", 100);
        return pool with
        {
            State = state, CapacityState = "active", CapacityDetail = null, FullPercent = 100,
            RemainingPercent = (double)(100m - (decimal)pool.Percent.Value)
        };
    }
}

internal sealed record ClaudeCapacityCard(DateTimeOffset GeneratedAt, ClaudeAccountIdentityMap Account,
    IReadOnlyList<ClaudeNativePool> Pools, string? Detail) : ClaudeCapacityResponse(GeneratedAt)
{
    public string BasisText => "按每个额度池的官方读数分别计算。未提供套餐额度与 Token 的兑换率，API 等价美元只用于记账。";
    /// <summary>What a pool that is overdrawn was reported at, by its window key. The pool itself says 100.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, double>? ReportedOver { get; init; }
}

internal sealed record ClaudeCapacityAccounts(DateTimeOffset GeneratedAt, IReadOnlyList<ClaudeCapacityCard> Accounts)
    : ClaudeCapacityResponse(GeneratedAt);

public sealed partial class ClaudeQuotaSignalStore
{
    // The overview reads only native evidence. The capacity route never
    // consumes these facts, even when a payment route or a rate is known.
    internal async Task<IReadOnlyList<ClaudeAccountModelUsage>> AttachRecordedUsageAsync(
        IReadOnlyList<ClaudeAccountModelUsage> rows, DateTimeOffset now, CancellationToken token)
    {
        if (ForecastBindings is not { } bindings) return rows;
        UsageEvidence evidence;
        try
        {
            evidence = await ReadUsageAsync(bindings, now, token);
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException
            or InvalidOperationException or FormatException or OverflowException)
        {
            // The exact ledger remains available when the optional evidence cannot be read.
            return rows;
        }
        return AttachRecordedUsage(rows, now, evidence);
    }

    internal async Task<UsageEvidence> ReadUsageAsync(NativeBindings bindings, DateTimeOffset now, CancellationToken token)
    {
        await using var connection = await OpenAsync(token, readOnly: true);
        await using var tx = connection.BeginTransaction(deferred: true);
        var db = new NativeRead(connection, tx, now, now, bindings.Identities, now.AddHours(-24));
        var links = await db.LinksAsync(token);
        var bridges = await db.BridgesAsync(links, bindings.Logins, token);
        var (profiles, readings) = await db.SignalsAsync(links, token);
        var (calls, decisions, side) = await db.MeterAsync(true, token);
        await tx.CommitAsync(token);
        var snapshot = new ClaudeSnapshot(new ClaudeForecastInput(now, now)
        {
            Live = true, Links = links, Bridges = bridges, Profiles = profiles, Readings = readings,
            Calls = calls, Decisions = decisions, SideCalls = side
        }, token);
        return new(snapshot.People, snapshot.Side, snapshot.Calls, snapshot.Observations);
    }

    internal IReadOnlyList<ClaudeAccountModelUsage> AttachRecordedUsage(
        IReadOnlyList<ClaudeAccountModelUsage> rows, DateTimeOffset now, UsageEvidence evidence)
    {
        var from = now.AddHours(-24);
        return rows.Select(row =>
        {
            if (row.IdentityMap is not { Status: "verified" } id
                || ForecastBindings?.ForScope(row.AccountKey) != id
                || evidence.People.SingleOrDefault(p => p.Actor.Owns(id.AccountKey, id.OrgKey)) is not { } person)
                return row;
            var actor = person.Actor;
            var warm = evidence.Side.Where(x => x.Kind == "keep-warm" && actor.Owns(x.AccountKey, x.OrgKey)
                && x.At >= from && x.At < now).ToArray();
            var charges = evidence.Calls.Where(x => !x.Conflict && actor.Owns(x.Account, x.Org)
                && x.At >= from && x.At < now).ToArray();
            var credits = charges.Where(x => x.Payment == "credits").ToArray();
            var pending = charges.Where(x => x.Payment is "unknown_route" or "conflict").Sum(x => x.Tokens);
            var models = charges.GroupBy(x => x.Model).Select(g => new ClaudeRecordedCost(g.Key,
                g.Sum(x => x.Tokens), g.All(x => x.Units.HasValue) ? g.Sum(x => x.Units) : null,
                g.Where(x => x.Units is null).Sum(x => x.Tokens))).ToArray();
            var observations = evidence.Observations.Where(o => actor.Same(o.Actor) && actor.Plan == id.Plan
                && actor.Tier == id.Tier && o.Fact.At >= from && o.Fact.At < now).Select(o => o.Fact).ToArray();
            var shares = observations.Where(r => r.Kind == ClaudeQuotaScopes.WeeklyScoped && r.LimitIndex.HasValue
                && r.Scope is not null && (r.AllowanceWeekly.HasValue || r.UsedWeekly.HasValue))
                .GroupBy(r => (r.Scope, r.LimitIndex)).Select(g => g.MaxBy(r => r.At)!)
                .Select(r => new ClaudeWeeklyShare(r.Scope!, r.LimitIndex!.Value, r.At, r.Reset,
                    r.AllowanceWeekly, r.UsedWeekly)).ToArray();
            var deltas = new List<ClaudeRecordedDelta>();
            foreach (var group in observations.Where(r => r.Kind is ClaudeQuotaScopes.FiveHour or ClaudeQuotaScopes.WeeklyAll
                && !ClaudeCapacityResponse.Off(r.IsActive, r.Percent) && r.Reset > r.At && r.Percent is >= 0 and <= 100 && !r.Rejected)
                .GroupBy(r => (r.Kind, r.Source, r.Instance, r.Reset, r.Step, r.Rounding)))
            {
                var first = group.MinBy(x => x.At)!;
                var last = group.MaxBy(x => x.At)!;
                if (first.At == last.At) continue;
                var paid = charges.Where(c => actor.Same(c.Owner) && c.Payment == "plan"
                    && c.Raw.BilledLimits?.Contains(first.Kind) == true
                    && c.Raw.SettledAt > first.At && c.Raw.SettledAt <= last.At).ToArray();
                deltas.Add(new(first.Kind, first.Source, first.Reset!.Value, first.At, last.At,
                    (double)((decimal)last.Percent!.Value - (decimal)first.Percent!.Value),
                    paid.Length > 0 ? paid.Sum(x => x.Tokens) : null));
            }
            return row with { Recorded24h = new(from, now, warm.Length,
                warm.All(x => x.EstimatedUsd.HasValue) ? warm.Sum(x => x.EstimatedUsd) : null,
                credits.Length, credits.Length > 0 || pending == 0 && charges.Length > 0 ? credits.Sum(x => x.Tokens) : null,
                pending, deltas, models, shares) };
        }).ToArray();
    }

    internal static async Task<object> ReadCapacityAsync(ClaudeQuotaSignalCollector collector,
        string? account, CancellationToken token, TimeProvider? clock = null)
    {
        var scope = (account ?? "all").Trim().ToLowerInvariant();
        var store = collector.Store;
        var status = collector.GetStatus();
        var index = store.CapturePools();
        if (status is not { State: "watching", LastPassAt: not null, LastError: null }
            || status.Logs.Any(log => !log.CaughtUp) || index.Bindings is not { } bindings)
            return new ClaudeUnavailable("observations_missing", "额度采集尚未完成，稍后重试。");

        var resolver = new ClaudeAccountAliasResolver(bindings, await store.GetAccountLabelsAsync(token));
        if (scope != "all")
        {
            var selected = resolver.Resolve(scope);
            if (selected.Account64 is null) return new ClaudeUnavailable(selected.Gap!, "请核对所选账户或别名。");
            scope = selected.Account64;
        }
        var unlinked = new ClaudeUnavailable("missing_account", "未找到唯一的当前组织与套餐。");
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var cards = new List<ClaudeCapacityCard>();
        foreach (var key in bindings.Logins.Select(x => x.AccountKey).Distinct().Order(StringComparer.Ordinal))
        {
            if (bindings.Identities.AccountHandle(key) is not { } handle || scope != "all" && scope != handle
                || bindings.ForScope(handle) is not { Status: "verified", Plan: { Length: > 0 }, Tier: { Length: > 0 } } id) continue;
            var entry = index.Accounts.SingleOrDefault(g => g.Matches(handle));
            var pools = entry?.Pools.Select(p => ClaudeCapacityResponse.Measure(p, id, now)).ToArray() ?? [];
            var detail = entry?.MultipleOrganizations == true ? "多个组织的读数无法区分。"
                : pools.Length == 0 ? "此账户尚无可核对的额度池读数。" : null;
            var over = entry?.Pools.Where(ClaudeCapacityResponse.Overdrawn).GroupBy(p => p.WindowKey)
                .ToDictionary(g => g.Key, g => g.Max(p => p.Percent!.Value));
            cards.Add(new(now, id, pools, detail) { ReportedOver = over is { Count: > 0 } ? over : null });
        }
        if (scope == "all") return new ClaudeCapacityAccounts(now, cards);
        return cards.Count == 1 ? cards[0] : unlinked;
    }
}
