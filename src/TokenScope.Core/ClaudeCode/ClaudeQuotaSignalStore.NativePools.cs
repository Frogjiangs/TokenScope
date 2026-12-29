using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeQuotaSignalStore
{
    internal sealed record AccountPools(
        Predicate<string> Matches, int Observations, bool MultipleOrganizations, ClaudeNativePool[] Pools);

    internal sealed record NativeLogin(string Instance, string AccountKey, string OrgKey);
    internal sealed record NativePlan(string? Plan, string? Tier, string? ObservationKey = null);
    internal sealed record NativeBindings(ClaudeIdentityDirectory Identities, NativeLogin[] Logins,
        IReadOnlyDictionary<NativeLogin, NativePlan>? Profiles)
    {
        public ClaudeAccountIdentityMap ForScope(string scope)
        {
            if (Identities.NativeAccount(scope) is not { } account) return new("unlinked");
            var logins = Logins.Where(x => x.AccountKey == account).ToArray();
            var orgs = logins.Select(x => x.OrgKey).Distinct().ToArray();
            if (orgs.Length != 1) return new("unlinked");
            var plans = logins.Select(x => Profiles?.GetValueOrDefault(x)).Distinct().ToArray();
            var current = plans.Length == 1 ? plans[0] : null;
            return new("verified", account, orgs[0], current?.Plan, current?.Tier);
        }
    }

    internal sealed record PoolIndex(AccountPools[] Accounts, int Quarantined, int Unlinked, NativeBindings? Bindings,
        IReadOnlyDictionary<string, ClaudeSignalResolution> Decisions)
    {
        /// <summary>Counts the verdicts of this run. A later one may take back what an earlier one said.</summary>
        public long Number { get; init; }
    }
    private PoolIndex _poolIndex = new([], 0, 0, null, new Dictionary<string, ClaudeSignalResolution>());
    private readonly object _poolGate = new();
    internal PoolIndex CapturePools()
    {
        lock (_poolGate) return _poolIndex;
    }
    internal NativeBindings? ForecastBindings => CapturePools().Bindings;

    // Reuse the collector's one complete, resolved snapshot. The HTTP request
    // neither scans the signals ledger nor reinterprets a provider instance.
    private bool PublishNativePools(
        IReadOnlyList<Signal> signals, IReadOnlyDictionary<string, ClaudeSignalResolution> decisions,
        IReadOnlyCollection<WaitingReading> held, ClaudeQuotaIdentities identities, DateTimeOffset now, Dictionary<string, List<Interval>> timelines,
        HashSet<string> ambiguousInstances, IReadOnlyDictionary<NativeLogin, NativePlan>? activeProfiles)
    {
        var latestReading = now + QuotaFigure.ClockTolerance;
        var accepted = new List<Signal>();
        int quarantined = 0, unlinked = 0;
        foreach (var signal in signals)
        {
            if (signal.At > latestReading || signal.Source is not (ClaudeQuotaSources.T3ProviderLog
                or ClaudeQuotaSources.T3SeedCsv or ClaudeQuotaSources.ClaudeConfigCache
                or ClaudeQuotaSources.DesktopPlanHistory)) continue;
            var decision = decisions[signal.Key];
            if (decision.Reason is not null) quarantined++;
            else if (decision.Account is null || decision.Org is null) unlinked++;
            else accepted.Add(signal);
        }

        var current = new List<NativeLogin>();
        foreach (var instance in timelines.Keys)
        {
            if (instance.StartsWith("desktop:", StringComparison.Ordinal) || ambiguousInstances.Contains(instance)
                || At(timelines, instance, now) is not { Conflict: false } active
                || identities.Issue(ClaudeIdentityKind.Account, active.Account) is not null
                || identities.Issue(ClaudeIdentityKind.Organization, active.Org) is not null) continue;
            // A sign-out or switch can precede the new cached-usage frame.
            // Current OAuth evidence may revoke a bridge, never create one.
            var login = new NativeLogin(instance, active.Account, active.Org);
            if (activeProfiles is null || activeProfiles.ContainsKey(login)) current.Add(login);
        }
        // A new fetch is evidence for this pass, not a change of login or plan.
        var bindings = new NativeBindings(identities.Freeze(), current.OrderBy(x => x.Instance, StringComparer.Ordinal).ToArray(),
            activeProfiles?.ToDictionary(x => x.Key, x => new NativePlan(x.Value.Plan, x.Value.Tier)));
        var profiles = ClaudeLogins.ResolveReplacements(
                signals.Where(s => s.At <= now && s.Source == ClaudeQuotaSources.ClaudeConfigProfile
                    && s.Conflict is null && decisions[s.Key].Reason is null),
                s => (s.Account, s.Org),
                s => s.At,
                s => (s.Plan, s.Tier),
                s => string.IsNullOrEmpty(s.Instance) ? null : s.Instance,
                s => s.Recorded == default ? (DateTimeOffset?)null : s.Recorded)
            .ToLookup(x => (x.Item.Account, x.Item.Org));

        bool SamePlan(Signal reading)
        {
            var owner = decisions[reading.Key];
            var cached = reading.Source == ClaudeQuotaSources.ClaudeConfigCache;
            var instance = cached
                ? reading.Instance?.StartsWith("t3:", StringComparison.Ordinal) == true ? reading.Instance[3..] : null
                : reading.Instance;
            if (instance is null || ambiguousInstances.Contains(instance) || activeProfiles is null
                || owner.Account is not { } account || owner.Org is not { } org) return false;
            bool Continuous(string name) => At(timelines, name, reading.At) is { Conflict: false } login
                && login.Account == account && login.Org == org
                && !timelines[name].Any(x => x.At >= reading.At && x.At <= now
                    && (x.Closed || x.Conflict || x.Account != account || x.Org != org));

            // Deduplication keeps the first label. Another instance must still
            // expose this exact cached observation and pass its own interval check.
            var principal = current.Find(x => x.AccountKey == account && x.OrgKey == org
                && (x.Instance == instance || cached && activeProfiles[x].ObservationKey == reading.Key && Continuous(x.Instance)));
            if (principal is null || activeProfiles[principal] is not { Plan: { } plan, Tier: { } tier }
                || !Continuous(instance)) return false;
            // A provider event has no plan field. It needs the plan visible at
            // the event, not one inferred from today's login or a past window.
            // While a login is being switched, the file holds the new account beside the old plan for a moment, under one
            // fetch time. Once the complete file has been read, that copy says nothing about later readings.
            var facts = profiles[(account, org)].Where(x => !(x.Replaced <= reading.At))
                .Select(x => x.Item).ToArray();
            var asOf = facts.Where(x => x.At <= reading.At).Max(x => (DateTimeOffset?)x.At);
            if (facts.Any(x => (x.At >= reading.At || x.At == asOf) && (x.Plan != plan || x.Tier != tier)))
                return false;
            return cached ? reading.Plan == plan && reading.Tier == tier : asOf is not null;
        }

        // S1 five_hour and S2 limit:session describe one pool. Dedicated
        // limits retain their individual key, including repeated labels.
        static string PoolOf(SignalWindow w) =>
            w.Scope is ClaudeQuotaScopes.FiveHour or ClaudeQuotaScopes.WeeklyAll ? w.Scope : w.Key;

        // A newer reading that waits for its verdict must not look like silence.
        var waiting = held.Where(h => h.Signal.At <= latestReading && h.Why != ClaudeQuotaSignalReader.EndedByReset
            && decisions[h.Signal.Key].Reason is not null).ToArray();
        ClaudeHeldReading? Waiting(string account, string? org, string pool, DateTimeOffset shown)
        {
            var newer = waiting.Where(h => h.Account == account && h.Org == org && h.Signal.At > shown)
                .SelectMany(h => h.Signal.Windows.Where(w => PoolOf(w) == pool).Select(w => (h.Signal.At, Window: w, h.Why)))
                .OrderBy(x => x.At).ToArray();
            if (newer.Length == 0) return null;
            var (at, window, why) = newer[^1];
            return new(at, newer[0].At, newer.Select(x => x.At).Distinct().Count(), window.Percent, window.ExactReset ?? window.Reset, why);
        }

        var accounts = new List<AccountPools>();
        foreach (var group in accepted.GroupBy(s => decisions[s.Key].Account!, StringComparer.Ordinal))
        {
            if (identities.BindAccount(group.Key) is not { } matches)
            {
                unlinked += group.Count();
                continue;
            }

            // A prior organization may still have an unexpired reading. Only
            // the uniquely verified live organization can disambiguate it.
            var organizations = current.Where(login => login.AccountKey == group.Key)
                .Select(login => login.OrgKey).Distinct().ToArray();
            var selected = organizations.Length == 1
                ? group.Where(s => decisions[s.Key].Org == organizations[0]) : group;
            var multipleOrgs = organizations.Length > 1 || selected.Select(s => decisions[s.Key].Org).Distinct().Skip(1).Any();
            var pools = multipleOrgs ? [] : selected
                .SelectMany(s => s.Windows.Where(w => w.Scope == ClaudeQuotaScopes.FiveHour
                        || ClaudeQuotaSignalReader.IsWeekly(w.Scope))
                    .Select(w => (Signal: s, Window: w)))
                .GroupBy(p => PoolOf(p.Window), StringComparer.Ordinal)
                .Select(g =>
                {
                    var (s, w) = g.OrderByDescending(p => p.Signal.At)
                        .ThenBy(p => p.Window.Step ?? double.PositiveInfinity).First();
                    var conflict = g.Any(p => p.Signal.At == s.At && p.Signal.Source == s.Source
                        && (p.Window.Percent, p.Window.ExactReset ?? p.Window.Reset, p.Window.Active)
                           != (w.Percent, w.ExactReset ?? w.Reset, w.Active));
                    var rejected = s.Rejected && ClaudeQuotaScopes.Normalize(s.RawType) == w.Scope;
                    var planConfirmed = SamePlan(s);
                    static QuotaPoint Point(Signal signal, SignalWindow window) =>
                        new(signal.At, window.ExactReset ?? window.Reset, window.Percent,
                            window.Status == "rejected" || signal.Rejected && ClaudeQuotaScopes.Normalize(signal.RawType) == window.Scope
                                ? null : window.Step, window.Rounding);

                    // The collector already has the resolved ledger, including after a restart. At most two
                    // reading lifetimes cover a fine reading and the one that preceded it.
                    var from = s.At - 2 * QuotaForecastV2Service.ReadingLifetime;
                    var earlier = g.Where(p => p.Signal.At < s.At && p.Signal.At > from)
                        .GroupBy(p => p.Signal.At).OrderByDescending(bucket => bucket.Key)
                        .Select(bucket =>
                        {
                            var (signal, window) = bucket.MinBy(p => p.Window.Step ?? double.PositiveInfinity);
                            var point = Point(signal, window);
                            return planConfirmed && window.Step < w.Step && !SamePlan(signal)
                                || bucket.Any(p => p.Signal.Source == signal.Source && Point(p.Signal, p.Window) != point)
                                ? point with { Step = null } : point;
                        });
                    var percent = conflict ? w.Percent : QuotaPoint.DisplayUsed(Point(s, w), earlier);
                    return new ClaudeNativePool(w.Scope, w.Key, w.Model, s.At, w.ExactReset ?? w.Reset,
                        w.Active, percent, s.Source, w.Status)
                    {
                        Rejected = rejected,
                        ReadPercent = w.Percent,
                        PlanConfirmed = planConfirmed,
                        CapacityState = conflict ? "conflict" : "unverified",
                        Held = Waiting(group.Key, decisions[s.Key].Org, g.Key, s.At)
                    };
                })
                .OrderBy(p => p.LimitScope, StringComparer.Ordinal).ThenBy(p => p.WindowKey, StringComparer.Ordinal)
                .ToArray();
            accounts.Add(new AccountPools(matches, group.Count(), multipleOrgs, pools));
        }

        var prior = CapturePools();
        var scopeChanged = prior.Bindings is not { } old || !old.Logins.SequenceEqual(bindings.Logins)
            || bindings.Logins.Any(x => old.Profiles?.GetValueOrDefault(x) != bindings.Profiles?.GetValueOrDefault(x))
            || !old.Identities.SameAs(bindings.Identities);
        var changed = scopeChanged || prior.Decisions.Count != decisions.Count
            || decisions.Any(x => prior.Decisions.GetValueOrDefault(x.Key) != x.Value)
            || prior.Quarantined != quarantined || prior.Unlinked != unlinked
            || prior.Accounts.Length != accounts.Count
            || prior.Accounts.Zip(accounts).Any(pair => pair.First.MultipleOrganizations != pair.Second.MultipleOrganizations
                || pair.First.Observations != pair.Second.Observations || !pair.First.Pools.SequenceEqual(pair.Second.Pools));
        if (changed)
        {
            lock (_poolGate)
            {
                _revisions?.Advance(Hosting.SnapshotSource.Claude, scopeChanged);
                _poolIndex = new PoolIndex(accounts.ToArray(), quarantined, unlinked, bindings, decisions) { Number = _poolIndex.Number + 1 };
            }
        }
        return changed;
    }

    internal static (IReadOnlyList<ClaudeAccountModelUsage> Accounts, ClaudeQuotaSummary Summary) AttachNativePools(
        IReadOnlyList<ClaudeAccountModelUsage> accounts, DateTimeOffset now,
        ClaudeQuotaSignalStore? store, ClaudeQuotaSignalStatus? status, ClaudeAccountAliasResolver? names = null)
    {
        var index = store?.CapturePools();
        var pending = status?.LastPassAt is null || status.State == "catching_up"
            || status.Logs.Any(log => !log.CaughtUp);
        var unlinked = index?.Unlinked ?? 0;
        foreach (var group in index?.Accounts ?? [])
        {
            if (group.MultipleOrganizations || !accounts.Any(row => group.Matches(row.AccountKey)))
                unlinked += group.Observations;
        }

        ClaudeAccountQuota ForAccount(string scope)
        {
            if (scope == ClaudeDesktopAccounts.Unassigned)
                return new("unlinked", "未归属的响应不能匹配到账户额度。", []);
            if (index is null || status?.LastPassAt is null)
                return new("unavailable", "尚未完成额度读数的首次核对。", []);
            var group = index.Accounts.FirstOrDefault(g => g.Matches(scope));
            if (group is null)
                return new("unlinked", "尚无与此账户身份一致的原生额度读数。", []);
            if (group.MultipleOrganizations)
                return new("unlinked", "此账户有多个组织的读数，无法确定当前额度池。", []);

            var identity = !pending && status.State == "watching" ? index.Bindings?.ForScope(scope) : null;
            var pools = group.Pools.Where(p => p.ObservedAt <= now + QuotaFigure.ClockTolerance)
                .Select(p => ClaudeCapacityResponse.Measure(p, identity, now)).ToArray();
            return pools.Length == 0 ? new("unavailable", "来源没有报告额度池读数。", [])
                : new("observed", pending ? "额度记录回放中，显示已核对的读数。" : "按各池最近一次原生观测。", pools);
        }

        return (accounts.Select(row => row with
            {
                Slot = names?.Resolve(row.AccountKey).Slot,
                Quota = ForAccount(row.AccountKey),
                IdentityMap = !pending && status?.State == "watching"
                    ? index?.Bindings?.ForScope(row.AccountKey) ?? new("unlinked") : new("unlinked")
            }).ToArray(),
            new ClaudeQuotaSummary(status?.State ?? "unavailable", status?.LastPassAt, pending,
                index?.Quarantined ?? 0, unlinked));
    }
}
