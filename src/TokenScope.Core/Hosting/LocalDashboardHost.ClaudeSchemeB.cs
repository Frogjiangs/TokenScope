using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private ClaudeSchemeBService? _claudeSchemeB;

    private void MapClaudeSchemeBEndpoints(WebApplication app)
    {
        AttachClaudeRevisions();
        _claudeSchemeB = new(_snapshotRevisions, (at, token) =>
            ClaudeSchemeBService.ProjectAsync(_claudeAnalytics?.Store, _claudeCollector?.GetStatus(),
                _claudeQuotaSignals, at, token), app.Lifetime.ApplicationStopping);
        OverviewClaudeQuota ??= ReadClaudeOverviewQuotaAsync;

        // The existing timeline delegate returns its payload directly. Translate
        // only a rejected account selector, without touching POST validators.
        app.Use(async (context, next) =>
        {
            try { await next(); }
            catch (ClaudeAccountException error) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = error.Gap }, context.RequestAborted);
            }
        });
        app.MapGet("/api/v1/claude/scheme-b", async Task<IResult> (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.Query.Count != 0) return Results.BadRequest(new { error = "invalid_query" });
            var view = await ReadClaudeSchemeBAsync(context.RequestAborted);
            // The native page can arrive before the updated overview. Never
            // change the shared snapshot or publish an offline label as a login.
            if (context.Request.Headers["X-TokenScope-History-Refs"] == "1"
                && view.RefreshState != "failed" && _overviewSnapshots is { } service)
                view = view with
                {
                    Accounts = [.. view.Accounts.Select(account => account.Owner is { } owner
                        ? account with { HistoryRef = service.Quota.ClaudeHistoryReference(ClaudeHistoryOwner(owner)) }
                        : account)]
                };
            return Results.Ok(view);
        });
    }

    private void AttachClaudeRevisions()
    {
        _claudeAnalytics?.Store.AttachRevisionTracker(_snapshotRevisions);
        _claudeQuotaSignals?.Store.AttachRevisionTracker(_snapshotRevisions);
    }

    internal Task<ClaudeSchemeBSnapshot> ReadClaudeSchemeBAsync(CancellationToken token)
    {
        AttachClaudeRevisions();
        return _claudeSchemeB!.ReadAsync(token);
    }

    private async Task<OverviewQuota> ReadClaudeOverviewQuotaAsync(DateTimeOffset at, int days, CancellationToken token)
    {
        AttachClaudeRevisions();
        var fence = _snapshotRevisions.Capture();
        var view = await ClaudeSchemeBService.ProjectAsync(_claudeAnalytics?.Store, _claudeCollector?.GetStatus(),
            _claudeQuotaSignals, at, token, days);
        if (view.Labels is { } labels && _claudeQuotaSignals?.Store.CapturePools().Bindings is { } bindings)
        {
            lock (_claudeOwners)
            {
                // A late read must not put back the labels of a former scope.
                var current = _snapshotRevisions.Capture();
                if ((current.BootId, current.ScopeEpoch) == (fence.BootId, fence.ScopeEpoch))
                {
                    _claudeLabels = labels;
                    RememberClaudeLogins(bindings, view.Accounts.Select(a => a.Owner).OfType<ClaudeSchemeBOwner>());
                    foreach (var account in view.Accounts)
                        if (account is { ScopeKey: { } scope, Owner: { } owner })
                            _claudeOwners.Add(scope, new(_claudeSlots[owner.Slot], fence.BootId, fence.ScopeEpoch));
                }
            }
        }
        return ProjectClaudeOverviewQuota(view);
    }

    // Each projection creates a fresh scope string. Its rows, figures and members keep that very
    // object alive. Equal keys from a later projection cannot replace the original slot or owner.
    private sealed class ClaudeLogin(ClaudeSchemeBOwner owner)
    {
        internal readonly ClaudeSchemeBOwner Owner = owner;
        internal bool Verified;
    }

    private sealed record ClaudeScope(ClaudeLogin Login, string BootId, long ReadIn);
    private readonly ConditionalWeakTable<string, ClaudeScope> _claudeOwners = new();
    private readonly Dictionary<string, ClaudeLogin> _claudeSlots = [];
    private ClaudeQuotaSignalStore.NativeBindings? _claudeBindings;
    private IReadOnlyDictionary<string, string> _claudeLabels = new Dictionary<string, string>();

    // Packets share a slot while its owner is unchanged. The collector tracks
    // individual instances even when there are no requests between scans.
    private void RememberClaudeLogins(ClaudeQuotaSignalStore.NativeBindings bindings, IEnumerable<ClaudeSchemeBOwner> owners)
    {
        foreach (var prior in _claudeSlots.Values) prior.Verified = false;
        foreach (var owner in owners)
        {
            if (!_claudeSlots.TryGetValue(owner.Slot, out var login) || login.Owner != owner)
                _claudeSlots[owner.Slot] = login = new(owner);
            login.Verified = true;
        }
        _claudeBindings = bindings;
    }

    private bool? OverviewAccountHeld(string provider, string scopeKey, string bootId, long scopeEpoch) => provider switch
    {
        "anthropic" => ClaudeAccountHeld(scopeKey, bootId, scopeEpoch),
        "google" => _agStore?.Has(scopeKey, bootId, scopeEpoch) == true,
        // OpenAI has one account at a time, and it is another one now.
        _ => false
    };

    private bool? ClaudeAccountHeld(string scopeKey, string bootId, long scopeEpoch)
    {
        lock (_claudeOwners)
        {
            if (!_claudeOwners.TryGetValue(scopeKey, out var scope) || scope.BootId != bootId || scope.ReadIn != scopeEpoch
                || _claudeQuotaSignals is not { } signals) return false;
            var known = scope.Login;
            if (signals.Store.CapturePools().Bindings is not { } bindings) return null;
            if (!ReferenceEquals(bindings, _claudeBindings))
                RememberClaudeLogins(bindings, ClaudeSchemeBService.Owners(bindings, _claudeLabels));
            if (_claudeSlots.GetValueOrDefault(known.Owner.Slot) != known) return false;
            if (known.Verified) return true;
            // A live binding under a different plan or slot supersedes an
            // unreadable copy. A pending login can keep history only.
            var owner = known.Owner;
            if (bindings.Identities.NativeAccount(owner.Account) is { } account
                && !bindings.Logins.Any(x => x.AccountKey == account)
                && signals.LoginPending(bindings, account, owner.Organization, owner.Plan, owner.Tier)) return null;
            _claudeSlots.Remove(known.Owner.Slot);
            return false;
        }
    }

    private static string ClaudeHistoryOwner(ClaudeSchemeBOwner owner) =>
        ClaudeQuotaSignalKeys.Digest(JsonSerializer.Serialize(owner));

    internal static OverviewQuota ProjectClaudeOverviewQuota(ClaudeSchemeBSnapshot view)
    {
        List<OverviewBalance> balances = [];
        List<OverviewLine> lines = [];
        foreach (var account in view.Accounts)
        {
            var owner = account.Owner is { } who ? ClaudeHistoryOwner(who) : null;
            if (account.Pools.Length == 0)
                balances.AddRange(OverviewUsageProjector.MissingBalances("anthropic").Where(b => b.Slot == account.Slot)
                    .Select(b => b with { Reasons = account.Reasons, ScopeKey = account.ScopeKey, Owner = owner, Account = account.Handle }));
            foreach (var pool in account.Pools)
            {
                var families = account.Bottlenecks.Where(b => b.LimitingPoolKeys.Contains(pool.PoolKey))
                    .Select(b => b.Family).ToArray();
                balances.Add(new("anthropic", account.ScopeKey, account.Slot, pool.PoolKey, pool.Model,
                    pool.ObservedAt, pool.ResetAt, pool.UsedPercent, pool.RemainingPercent, null, null,
                    families, pool.State, "native", ClaudeSchemeBService.Expires(pool),
                    pool.State == "active" ? pool.ConversionReasons : [pool.State, .. pool.ConversionReasons])
                    { Owner = owner, Pool = new(account.Slot, pool.Scope, pool.Model), Verdicts = view.Verdicts, Account = account.Handle });
            }
            foreach (var group in account.History.GroupBy(r => r.PoolKey))
            {
                var current = account.Pools.FirstOrDefault(p => p.PoolKey == group.Key);
                lines.Add(new("anthropic", account.ScopeKey, group.Key,
                    group.Select(r => new OverviewPoint(r.ObservedAt, r.UsedPercent, r.ResetAt,
                        r.State == "observed" ? null : r.State)).ToArray(),
                    account.HistoryTruncated ? ["history_truncated"] : [])
                {
                    Pool = new(account.Slot, current?.Scope ?? group.First().Scope, current?.Model)
                });
            }
        }
        return new(balances.ToArray(), lines.ToArray());
    }
}
