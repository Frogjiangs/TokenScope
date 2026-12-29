using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

namespace TokenScope.Core.Analytics;

internal sealed record OverviewQuery(string Route, TimeZoneInfo Zone, string View = "overview",
    int Days = 1, string Range = "1h", int Hours = 1, int BucketSeconds = 60)
{
    public string Key => $"overview/{Route}/{Zone.Id}/all/{View}/{Days}/{Range}/{BucketSeconds}";

    public static TimeZoneInfo LocalZone()
    {
        var local = TimeZoneInfo.Local;
        if (local.HasIanaId || local.Id == "UTC") return local;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var id)
            ? AnalyticsCalendar.Resolve(id) : throw new ArgumentException("Local time zone has no IANA identifier.");
    }

    public static OverviewQuery? Parse(string route, IQueryCollection query)
    {
        string[] keys = route switch
        {
            "bootstrap" => ["tz"], "snapshot" => ["tz", "view", "scope"],
            "quota-history" => ["tz", "view", "days"], "token-flow" => ["tz", "view", "range", "bucketSeconds"],
            _ => []
        };
        if (keys.Length == 0 || query.Any(p => !keys.Contains(p.Key) || p.Value.Count != 1
            || string.IsNullOrWhiteSpace(p.Value[0]))) return null;
        string? Value(string key) => query[key].FirstOrDefault();
        var view = Value("view") ?? (route == "snapshot" ? null : "overview");
        if (view is not ("overview" or "openai" or "anthropic" or "google" or "deepseek") ||
            Value("scope") is not (null or "all")) return null;
        if (!int.TryParse(Value("days") ?? "1", NumberStyles.None, CultureInfo.InvariantCulture, out int days)
            || days is < 1 or > 90) return null;
        var range = Value("range") ?? "1h";
        var (hours, seconds) = range switch
        {
            "1h" => (1, 60), "6h" => (6, 300), "24h" => (24, 900),
            "7d" => (168, 3600), "30d" => (720, 14400), "90d" => (2160, 43200), _ => (0, 0)
        };
        if (seconds == 0 || Value("bucketSeconds") is { } bucket && bucket != seconds.ToString(CultureInfo.InvariantCulture))
            return null;
        try
        {
            var zone = Value("tz") is { } tz ? AnalyticsCalendar.Resolve(tz) : LocalZone();
            if (zone.Id != "UTC" && !zone.HasIanaId) return null;
            return new(route, zone, view, days, range, hours, seconds);
        }
        catch (ArgumentException) { return null; }
    }
}

internal sealed record OverviewWatermarks(DateTimeOffset? Codex, DateTimeOffset? Claude, DateTimeOffset? T3, DateTimeOffset? Ag);
internal sealed record OverviewRead(OverviewViews Views, OverviewWatermarks RecordedThroughBySource)
{
    internal QuickLookSnapshot? QuickLook { get; init; }
    internal QuotaReading? Quota { get; init; }
    public static OverviewRead Empty(OverviewQuery query, DateTimeOffset at) =>
        new(OverviewUsageProjector.Build(query, at, OverviewLedger.Missing, OverviewLedger.Missing,
            OverviewT3.Missing, new([], [])), new(null, null, null, null));
}

internal sealed record OverviewSnapshot(SnapshotFence Fence, long SnapshotSeq, DateTimeOffset AsOf,
    OverviewRead Data, string RefreshState, bool RefreshPending)
{
    public DateTimeOffset? ValidUntil => Data.Views.Overview.Balances.Min(x => x.ValidUntil);
    /// <summary>The scope the accounts in the data are named by. It stays when the data go on into the next one.</summary>
    internal long ReadIn { get; init; } = Fence.ScopeEpoch;
    private List<(string Provider, string Scope, bool Confirmed)>? CarriedAccounts { get; init; }

    // Completing a failed scan or reading new labels in another query need not advance the epoch.
    // Recheck only the accounts carried over from an earlier scope, with their original keys.
    internal SnapshotSource PendingWithdrawal(OverviewAccountHeld? held)
    {
        var changed = SnapshotSource.None;
        if (CarriedAccounts is not null && held is not null)
            foreach (var (provider, scope, confirmed) in CarriedAccounts)
            {
                var answer = held(provider, scope, Fence.BootId, ReadIn);
                if (answer == false || confirmed && answer is null) changed |= QuotaFigureBook.SourceOf(provider);
            }
        return changed;
    }

    public Dictionary<string, object?> Payload(OverviewQuery query)
    {
        var panel = Data.Views.Select(query.View);
        var history = query.Route == "quota-history";
        var flow = query.Route == "token-flow";
        var reasons = history ? panel.QuotaHistory.SelectMany(l => l.Reasons)
            : flow ? panel.TokenFlow.SelectMany(s => s.Reasons) : panel.Reasons.AsEnumerable();
        if (RefreshState == "failed") reasons = reasons.Append("refresh_failed");
        if (RefreshPending) reasons = reasons.Append("refresh_pending");
        var available = history ? panel.QuotaHistory.Any(l => l.Points.Any(p => p.UsedPercent.HasValue))
            : flow ? panel.TokenFlow.Any(s => s.Buckets.Any(b => b.Exact.HasValue))
            : panel.Usage.Any(p => p.Exact.HasValue || p.OpenaiEstimatedDelta.HasValue)
              || panel.Balances.Any(b => b.UsedPercent.HasValue)
              || panel.QuotaHistory.Any(l => l.Points.Any(p => p.UsedPercent.HasValue));
        var through = Data.RecordedThroughBySource;
        bool complete = panel.Usage.All(p => p.Coverage == "complete") &&
            through.Codex >= AsOf && through.Claude >= AsOf && through.T3 >= AsOf && through.Ag >= AsOf
            && !RefreshPending && !reasons.Any();
        var result = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["bootId"] = Fence.BootId, ["scopeEpoch"] = Fence.ScopeEpoch,
            ["snapshotSeq"] = SnapshotSeq, ["inputRevisions"] = Fence.InputRevisions, ["asOf"] = AsOf,
            ["validUntil"] = history || flow ? null : panel.Balances.Min(b => b.ValidUntil),
            ["coverage"] = !available ? "unavailable" : complete ? "complete" : "partial",
            ["refreshState"] = RefreshState, ["refreshPending"] = RefreshPending, ["reasons"] = reasons.Distinct().ToArray(),
            ["tz"] = query.Zone.Id, ["scope"] = "all", ["recordedThroughBySource"] = through
        };
        if (query.Route == "bootstrap")
        {
            result["defaultView"] = "overview";
            result["views"] = Data.Views;
        }
        else
        {
            result["view"] = query.View;
            if (history)
            {
                result["days"] = query.Days;
                result["quotaHistory"] = panel.QuotaHistory;
            }
            else if (flow)
            {
                result["range"] = query.Range;
                result["bucketSeconds"] = query.BucketSeconds;
                result["tokenFlow"] = panel.TokenFlow;
            }
            else result["panel"] = panel;
        }
        return result;
    }

    internal OverviewSnapshot WithdrawExpired(DateTimeOffset now)
    {
        OverviewPanel Withdraw(OverviewPanel panel) => panel with
        {
            // What was used stays a fact of its time, as for a reading that was already old when it was collected.
            Balances = panel.Balances.Select(b => b.ValidUntil <= now ? b with
            {
                RemainingPercent = null, RemainingTokens = null, FullTokens = null, ValidUntil = null,
                State = "expired", Basis = "gap", LimitingFamilies = [], Reasons = ["expired"]
            } : b).ToArray(),
            Reasons = panel.Balances.Any(b => b.ValidUntil <= now) && !panel.Reasons.Contains("expired", StringComparer.Ordinal)
                ? [.. panel.Reasons, "expired"] : panel.Reasons
        };
        var v = Data.Views;
        return this with { Data = Data with { Views = new(Withdraw(v.Overview), Withdraw(v.Openai),
            Withdraw(v.Anthropic), Withdraw(v.Google), v.Deepseek) } };
    }

    // An account that is gone takes its own windows with it. What has been used, and the quota of everybody else,
    // stays until there is something newer. A line of OpenAI names a series, not an account: it is what has been.
    internal OverviewSnapshot WithoutAccountsOf(SnapshotSource changed, OverviewAccountHeld? held, DateTimeOffset now)
    {
        var known = new Dictionary<(string Provider, string? Scope), bool?>();
        bool Changed(string provider) => (changed & QuotaFigureBook.SourceOf(provider)) != 0;
        var carried = CarriedAccounts?.Where(p => !Changed(p.Provider)).ToList();
        bool? Held(string provider, string? scope)
        {
            if (!Changed(provider)) return true;
            if (scope is null || held is null) return false;
            if (!known.TryGetValue((provider, scope), out var answer))
            {
                known.Add((provider, scope), answer = held(provider, scope, Fence.BootId, ReadIn));
                if (answer is null || answer == true && provider == "anthropic")
                    (carried ??= []).Add((provider, scope, answer == true));
            }
            return answer;
        }
        OverviewPanel Without(OverviewPanel panel)
        {
            var gaps = new HashSet<(string, string?, string?)>();
            return panel with
            {
                Balances = panel.Balances.SelectMany(b => Held(b.Provider, b.ScopeKey) == true ? [b] : OverviewUsageProjector.MissingBalances(b.Provider)
                    .Where(gap => (gap.Slot, gap.Model) == (b.Slot, b.Model) && gaps.Add((b.Provider, b.Slot, b.Model)))).ToArray(),
                QuotaHistory = panel.QuotaHistory.GroupBy(line => line.Provider).SelectMany(lines =>
                    lines.Where(line => line.Provider == "openai" || Held(line.Provider, line.ScopeKey) != false).ToArray() is { Length: > 0 } left
                        ? left : [new OverviewLine(lines.Key, null, null, [], ["no_history"])]).ToArray()
            };
        }
        var v = Data.Views;
        var views = new OverviewViews(Without(v.Overview), Changed("openai") ? Without(v.Openai) : v.Openai,
            Changed("anthropic") ? Without(v.Anthropic) : v.Anthropic, Changed("google") ? Without(v.Google) : v.Google, v.Deepseek);
        var look = Data.QuickLook;
        if (look is not null)
        {
            // A pool stands under each model it limits. The small windows know it once.
            var pools = views.Overview.Balances.Where(b => Changed(b.Provider)).DistinctBy(b => (b.Provider, b.ScopeKey, b.Slot, b.PoolKey)).ToArray();
            var left = QuickLookProjector.Build(new(pools, views.Overview.QuotaHistory), null, look.AsOf, TimeZoneInfo.Utc, now).Rows;
            look = look with { Rows = [.. look.Rows.Where(row => !Changed(row.Provider)).Concat(left)
                .OrderBy(row => row.Provider switch { "openai" => 0, "anthropic" => 1, _ => 2 })] };
        }
        // The host matches members against this packet. A withdrawn line must not lend
        // its old key to the same account if it signs back in at a different instance.
        var quota = Data.Quota;
        if (quota is not null)
            quota = quota with
            {
                Owners = [.. quota.Owners.Where(o => Held(o.Provider, o.ScopeKey) != false)],
                Figures = [.. quota.Figures.SelectMany(f => Held(f.Provider, f.ScopeKey) switch
                {
                    true => [f],
                    // A transient .claude.json read failure returns null rather than a confirmed sign-out:
                    // preserve the last valid figure as unconfirmed instead of clearing it to "none".
                    null => [(f.Hold is "conflict" or "inactive" ? f : f with { Hold = "unconfirmed" }).At(now)],
                    false => Array.Empty<QuotaFigure>()
                })]
            };
        var kept = this with { Data = Data with { Views = views, QuickLook = look, Quota = quota }, CarriedAccounts = carried };
        return kept.ValidUntil <= now ? kept.WithdrawExpired(now) : kept;
    }
}

internal sealed record OverviewRebuildPacing(TimeSpan Viewed, TimeSpan Idle, TimeSpan ViewerWindow, TimeSpan StartupGrace)
{
    /// <summary>How soon a change is followed while a rebuild is cheap. Without it the fixed intervals above apply.</summary>
    public TimeSpan? ViewedLeast { get; init; }
    public TimeSpan? IdleLeast { get; init; }

    // Rebuilding may take a third of the time for a page that asks, a tenth while someone looks and a
    // fiftieth otherwise. A slow one is followed by a longer pause, but never by a longer one than the
    // fixed interval.
    internal TimeSpan Pause(TimeSpan took, bool viewed, bool asked)
    {
        var (least, most, share) = asked ? (ViewedLeast, Viewed, 3) : viewed ? (ViewedLeast, Viewed, 10) : (IdleLeast, Idle, 50);
        if (least is not { } soonest || took * share > most) return most;
        return took * share > soonest ? took * share : soonest;
    }
}

/// <summary>
/// Whether an account is still signed in, by the name a snapshot read in that scope gave it.
/// Null means a failed read: keep history at its original time, without confirming a balance.
/// Must not read a file or a database to tell.
/// </summary>
internal delegate bool? OverviewAccountHeld(string provider, string scopeKey, string bootId, long scopeEpoch);

/// <summary>A source of the ledger that is usually a little behind what has been written.</summary>
/// <param name="HasUnread">True if it has noticed something it has not recorded yet. It must not read a file or a database to tell.</param>
/// <param name="ReadNowAsync">Records what there is now instead of after the usual pause.</param>
internal sealed record OverviewSource(Func<bool> HasUnread, Func<CancellationToken, Task> ReadNowAsync);

internal sealed class OverviewSnapshotService(ISnapshotRevisionTracker tracker,
    Func<OverviewQuery, DateTimeOffset, CancellationToken, Task<OverviewRead>> read,
    CancellationToken stopping, TimeProvider? clock = null, Task? startup = null,
    OverviewRebuildPacing? pacing = null, IReadOnlyList<OverviewSource>? sources = null,
    OverviewAccountHeld? accountHeld = null, string? quotaFile = null)
{
    internal QuotaFigureBook Quota { get; } = new(tracker, accountHeld, quotaFile);

    // The page shows what has arrived after the first wait. What the ledger had before is not kept back for that
    // long. If a source needs longer, the page is told that more is coming, for as long as the last.
    internal TimeSpan FirstWait { get; init; } = TimeSpan.FromMilliseconds(300);
    internal TimeSpan NewsWait { get; init; } = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan LastWait = TimeSpan.FromSeconds(5);

    private sealed class Entry(OverviewQuery query)
    {
        public readonly OverviewQuery Query = query;
        public OverviewSnapshot? Value;
        public bool Running;
        public bool HasPublishedData;
        /// <summary>What is shown is only the shape of an answer.</summary>
        public bool Blank;
        public TaskCompletionSource Published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset Accessed;
        public DateTimeOffset RetryAt;
        public bool RefreshDisplay;
        /// <summary>How long the last read took.</summary>
        public TimeSpan Took;
        /// <summary>When a page last asked for this by itself.</summary>
        public DateTimeOffset AskedAt;
        /// <summary>The next rebuild begins with the sources, for a page that is not going to look for long.</summary>
        public bool CatchUp;
        public DateTimeOffset CaughtUpAt;
        /// <summary>What is shown was withdrawn or failed, so it cannot be declared current without a read.</summary>
        public bool MustRead;

        public void SignalPublished()
        {
            var prev = Published;
            Published = new(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult();
        }
    }

    private static bool Dominates(SnapshotFence a, SnapshotFence b) =>
        a.BootId == b.BootId
        && a.ScopeEpoch == b.ScopeEpoch
        && a.InputRevisions.Codex >= b.InputRevisions.Codex
        && a.InputRevisions.Claude >= b.InputRevisions.Claude
        && a.InputRevisions.T3 >= b.InputRevisions.T3
        && a.InputRevisions.Ag >= b.InputRevisions.Ag
        && a.InputRevisions.Backfill >= b.InputRevisions.Backfill;

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _startedAt = (clock ?? TimeProvider.System).GetUtcNow();
    private DateTimeOffset _lastViewerAt;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private bool InStartupGrace(DateTimeOffset now) =>
        pacing is not null && now - _startedAt < pacing.StartupGrace;

    // A miss publishes a complete *shape*, not a blocking wait on all collectors.
    // All four panels are swapped in one TryPublish callback.
    public OverviewSnapshot Get(OverviewQuery query, bool viewer = true) => Get(query, viewer, followUp: false);

    // A follow-up asks for the packet it was promised. It never begins another round itself.
    private OverviewSnapshot Get(OverviewQuery query, bool viewer, bool followUp)
    {
        bool asked = viewer && !followUp;
        bool page = asked && pacing?.ViewedLeast is not null && query.Route is "bootstrap" or "snapshot";
        bool unread = page && sources?.Any(source => source.HasUnread()) == true;
        lock (_gate)
        {
            var now = Now;
            if (viewer) _lastViewerAt = now;
            if (!_cache.TryGetValue(query.Key, out var entry))
                _cache.Add(query.Key, entry = new(query));
            entry.Accessed = now;
            // Nobody has asked for a while. Whoever does now has just come back, often only for a few seconds.
            bool returned = page && now - entry.AskedAt > pacing!.ViewerWindow;
            if (page) entry.AskedAt = now;
            var pause = pacing is null || returned ? TimeSpan.Zero
                : pacing.Pause(entry.Took, now - _lastViewerAt <= pacing.ViewerWindow, asked);
            // A page that keeps asking without saying what it already has is not promised something newer every time.
            unread = (unread || returned && sources is { Count: > 0 }) && (now >= entry.CaughtUpAt + pause || now < entry.CaughtUpAt);
            while (true)
            {
                var current = tracker.Capture();
                bool reset = false;
                bool expired = false;
                var value = InScope(entry, current, now);
                if (value is null || !ReferenceEquals(value, entry.Value))
                {
                    // The very first packet does not wait for the sources.
                    (reset, unread) = (true, false);
                    // Another account of one provider leaves the numbers of all others as they are.
                    bool blank = value is null;
                    var next = value ?? new OverviewSnapshot(current, 0, now, OverviewRead.Empty(query, now), "refreshing", true);
                    if (!tracker.TryPublish(query.Key, next.Fence, (seq, _) =>
                    {
                        (entry.HasPublishedData, entry.Blank) = (false, blank);
                        entry.Value = next with { SnapshotSeq = seq, RefreshState = "refreshing", RefreshPending = true };
                    })) continue;
                    entry.RetryAt = default;
                }
                else if (value.ValidUntil <= now)
                {
                    expired = true;
                    var withdrawn = value.WithdrawExpired(now);
                    if (!tracker.TryPublish(query.Key, value.Fence, (seq, _) =>
                        entry.Value = withdrawn with { SnapshotSeq = seq, RefreshState = "refreshing", RefreshPending = true }))
                        continue;
                }
                var result = entry.Value!;
                bool outdated = entry.RefreshDisplay || result.RefreshPending || result.RefreshState == "failed" || result.Fence != current ||
                    now >= result.AsOf.AddMinutes(1) ||
                    result.ValidUntil <= now.AddSeconds(3) && result.ValidUntil > result.AsOf.AddSeconds(3);
                if (!entry.Running && !stopping.IsCancellationRequested && now >= entry.RetryAt && (outdated || unread))
                {
                    bool urgent = reset || expired || !entry.HasPublishedData || entry.RefreshDisplay
                        || result.RefreshState == "failed"
                        || result.ValidUntil <= now.AddSeconds(3) && result.ValidUntil > result.AsOf.AddSeconds(3)
                        || InStartupGrace(now);
                    if (pacing is null || urgent || unread || now >= result.AsOf + pause || now < result.AsOf)
                    {
                        entry.Running = true;
                        _ = Task.Run(() => RebuildAsync(entry));
                    }
                }
                // Marking the packet below hides these two. The other reasons are looked at again before a read.
                entry.MustRead |= expired || result.RefreshState == "failed";
                if (unread && entry.Running) (entry.CatchUp, entry.CaughtUpAt) = (true, now);
                if (pacing is not null && viewer && !result.RefreshPending && (unread || result.Fence != current) && entry.Running
                    && tracker.TryPublish(query.Key, result.Fence, (seq, _) =>
                        entry.Value = result with { SnapshotSeq = seq, RefreshState = "refreshing", RefreshPending = true }))
                    result = entry.Value!;
                if (tracker.Capture().ScopeEpoch == result.Fence.ScopeEpoch) return result;
            }
        }
    }

    // The page and small windows use the same check. A blank packet cannot cross a scope change.
    private OverviewSnapshot? InScope(Entry entry, SnapshotFence current, DateTimeOffset now)
    {
        if (entry.Value is not { } value || value.Fence.BootId != current.BootId) return null;
        var changed = value.PendingWithdrawal(accountHeld);
        if (value.Fence.ScopeEpoch == current.ScopeEpoch && changed == SnapshotSource.None) return value;
        if (entry.Blank) return null;
        return value.WithoutAccountsOf(tracker.ScopeChangedSince(value.Fence.ScopeEpoch) | changed, accountHeld, now)
            with { Fence = value.Fence with { ScopeEpoch = current.ScopeEpoch } };
    }

    // The first paint is always immediate. Only a browser that already has
    // this exact pending packet may wait for its producer. Do not queue a
    // second rebuild or hold a transaction, and never delay an expiry.
    internal async Task<OverviewSnapshot> AfterPendingAsync(OverviewQuery query, string receipt,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = Get(query, viewer: true, followUp: true);
        if (query.Route != "bootstrap" || !current.RefreshPending || current.RefreshState != "refreshing" ||
            receipt != $"{current.Fence.BootId}/{current.Fence.ScopeEpoch}/{current.SnapshotSeq}")
            return current;
        Task? publication = null;
        lock (_gate)
        {
            if (_cache.TryGetValue(query.Key, out var entry) && entry.Running && ReferenceEquals(entry.Value, current))
                publication = entry.Published.Task;
        }
        if (publication is not null)
        {
            var maxWait = TimeSpan.FromMilliseconds(2500);
            if (current.ValidUntil is { } expiry && expiry - Now < maxWait) maxWait = expiry - Now;
            if (maxWait > TimeSpan.Zero)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
                try { await publication.WaitAsync(maxWait, linked.Token); }
                catch (TimeoutException) { }
            }
        }
        return AfterWait(query);
    }

    private OverviewSnapshot AfterWait(OverviewQuery query)
    {
        lock (_gate)
        {
            var current = tracker.Capture();
            if (_cache.TryGetValue(query.Key, out var entry) && entry.Value is { } latest &&
                (latest.Fence.BootId, latest.Fence.ScopeEpoch) == (current.BootId, current.ScopeEpoch) && !(latest.ValidUntil <= Now)
                && latest.PendingWithdrawal(accountHeld) == SnapshotSource.None)
                return latest;
        }
        return Get(query, viewer: true, followUp: true);
    }

    internal bool Rebuilding(OverviewQuery query)
    {
        lock (_gate) return _cache.TryGetValue(query.Key, out var entry) && entry.Running;
    }

    // True while a page request was seen within the window. A backward clock step counts as seen.
    internal bool ViewerSeenWithin(TimeSpan window)
    {
        lock (_gate)
        {
            if (_lastViewerAt == default) return false;
            var elapsed = Now - _lastViewerAt;
            return elapsed < TimeSpan.Zero || elapsed <= window;
        }
    }

    // On-demand range endpoints (quota-history / token-flow): avoid returning empty cold skeletons
    // or stale-revision cached snapshots when a fresh rebuild only takes ~5-110 ms. If it takes longer, what
    // was read before is an answer. An empty shape is not: the page would show it instead of what it has.
    public async Task<OverviewSnapshot> GetRangeAsync(OverviewQuery query, CancellationToken ct)
    {
        var target = tracker.Capture();
        var snap = Get(query);
        bool blank;
        lock (_gate) blank = _cache.TryGetValue(query.Key, out var asked) && asked.Blank;
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        cap.CancelAfter(TimeSpan.FromSeconds(blank ? 25 : 4));
        while (true)
        {
            Task? waitTask = null;
            lock (_gate)
            {
                if (_cache.TryGetValue(query.Key, out var entry) && entry.Value is { } cur)
                {
                    snap = cur;
                    bool fresh = entry.HasPublishedData && (Dominates(cur.Fence, target) || cur.Fence.ScopeEpoch > target.ScopeEpoch);
                    if (fresh || (!entry.Running && cur.RefreshState == "failed")) break;
                    if (!entry.Running && !stopping.IsCancellationRequested)
                    {
                        entry.Running = true;
                        _ = Task.Run(() => RebuildAsync(entry));
                    }
                    waitTask = entry.Published.Task;
                }
                else break;
            }
            try { await waitTask.WaitAsync(cap.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                break;
            }
        }
        return accountHeld is null ? snap : AfterWait(query);
    }

    private (SnapshotFence Fence, QuickLookSnapshot Look)? _recentWindows;
    private (string BootId, long ScopeEpoch, DateTimeOffset Floor)? _windowsWithdrawn;
    internal event Action? CurrentWindowsChanged;
    /// <summary>A reading came in between two overviews.</summary>
    internal event Action? QuotaChanged;
    internal sealed record WindowUpdate(string BootId, long ScopeEpoch, DateTimeOffset AsOf, QuickLookRow[] Rows);

    private static bool SameWindow(QuickLookRow a, QuickLookRow b) =>
        !string.IsNullOrEmpty(a.WindowName) && !string.IsNullOrEmpty(b.WindowName)
            ? string.Equals(a.WindowName, b.WindowName, StringComparison.Ordinal)
            : a.Minutes == b.Minutes;

    // Missing placeholders have no usable clock. An empty bootstrap can also
    // be a cold cache, so only the live reader can announce a withdrawal.
    private static bool Rewinds(QuickLookRow[] known, QuickLookRow[] incoming) =>
        incoming.Any(next => next.Provider == "openai" && next.State != "missing" && known.Any(row =>
            row.Provider == "openai" && row.State != "missing" &&
            SameWindow(row, next) && row.ObservedAt > next.ObservedAt));

    private static bool RevivesWithdrawn(QuickLookRow[] rows, DateTimeOffset floor) =>
        rows.Any(row => row.Provider == "openai" && row.RemainingPercent.HasValue && row.ObservedAt <= floor);

    // OpenAI's windows go on when another provider has another account.
    private bool SameOwner(string bootId, long scopeEpoch, SnapshotFence fence) => bootId == fence.BootId &&
        (scopeEpoch == fence.ScopeEpoch || (tracker.ScopeChangedSince(scopeEpoch) & SnapshotSource.Codex) == 0);

    internal WindowUpdate? PeekWindowUpdate()
    {
        lock (_gate)
        {
            var fence = tracker.Capture();
            if (_recentWindows is not { } recent || !SameOwner(recent.Fence.BootId, recent.Fence.ScopeEpoch, fence) ||
                recent.Look.AsOf > Now) return null;
            return new(fence.BootId, fence.ScopeEpoch, recent.Look.AsOf, recent.Look.At(Now).Rows);
        }
    }

    // Account monitoring already reads these windows. Preserve their clocks
    // independently of the slower usage ledger and never merge two owners.
    internal void PublishCurrentWindows(SnapshotFence fence, DateTimeOffset at, QuotaAssessment assessment)
    {
        var quota = new OverviewQuota([], []) { CodexWindows = assessment.Windows };
        if (Quota.Take(fence, QuotaFigures.Read(quota, at, "openai"), at, Now)) QuotaChanged?.Invoke();
        // Wake a stream once per changed group, outside the snapshot lock.
        if (PublishRows(fence, at, quota)) CurrentWindowsChanged?.Invoke();
    }

    private bool PublishRows(SnapshotFence fence, DateTimeOffset at, OverviewQuota quota)
    {
        var look = QuickLookProjector.Build(quota, null, at, TimeZoneInfo.Utc);
        var notify = false;
        lock (_gate)
        {
            var current = tracker.Capture();
            if (current.BootId != fence.BootId || current.ScopeEpoch != fence.ScopeEpoch) return false;
            if (_recentWindows is { } previous && SameOwner(previous.Fence.BootId, previous.Fence.ScopeEpoch, fence) &&
                (previous.Look.AsOf > at || Rewinds(previous.Look.Rows, look.Rows))) return false;
            if (_windowsWithdrawn is { } withdrawn && SameOwner(withdrawn.BootId, withdrawn.ScopeEpoch, fence) &&
                RevivesWithdrawn(look.Rows, withdrawn.Floor)) return false;
            foreach (var entry in _cache.Values)
            {
                if (entry.Value is not { } snapshot || !SameOwner(snapshot.Fence.BootId, snapshot.Fence.ScopeEpoch, fence) ||
                    snapshot.Data.QuickLook is not { } known) continue;
                if (known.Rows.Any(row => row.Provider == "openai" && row.State != "missing" && row.ObservedAt > at) ||
                    Rewinds(known.Rows, look.Rows)) return false;
            }
            notify = _recentWindows is not { } last || !SameOwner(last.Fence.BootId, last.Fence.ScopeEpoch, fence) ||
                !last.Look.Rows.SequenceEqual(look.Rows);
            if (look.Rows.Length == 0)
            {
                DateTimeOffset? floor = _windowsWithdrawn is { } old && SameOwner(old.BootId, old.ScopeEpoch, fence) ? old.Floor : null;
                void Remember(QuickLookRow[] rows)
                {
                    foreach (var row in rows)
                        if (row.Provider == "openai" && row.State != "missing" && row.ObservedAt is { } seen &&
                            (floor is null || seen > floor.Value)) floor = seen;
                }
                if (_recentWindows is { } prior && SameOwner(prior.Fence.BootId, prior.Fence.ScopeEpoch, fence)) Remember(prior.Look.Rows);
                foreach (var entry in _cache.Values)
                    if (entry.Value is { } snapshot && SameOwner(snapshot.Fence.BootId, snapshot.Fence.ScopeEpoch, fence) &&
                        snapshot.Data.QuickLook is { } known)
                        Remember(known.Rows);
                if (floor is { } value) _windowsWithdrawn = (fence.BootId, fence.ScopeEpoch, value);
                else _windowsWithdrawn = null;
            }
            else if (look.Rows.Any(r => r.RemainingPercent.HasValue)) _windowsWithdrawn = null;
            _recentWindows = (fence, look);
        }
        return notify;
    }

    // Do not call Get here. A tray read must never touch the ledger, mark
    // the browser as open, or extend a cached observation's life.
    internal QuickLookSnapshot? PeekQuickLook(OverviewQuery startup)
    {
        lock (_gate)
        {
            var now = Now;
            var figures = Quota.Peek(now) ?? [];
            // Before the first read there are at least the figures of the last run.
            if ((PeekRows(startup, now) ?? (figures.Length == 0 ? null : new(_startedAt, _startedAt, [], null, "unavailable"))) is not { } look) return null;
            var shown = look with { Quota = figures };
            // Whoever draws this looks first whether it is still the same.
            if (_smallWindows is { } last && last.Rows.SequenceEqual(shown.Rows) && last == shown with { Rows = last.Rows }) return last;
            return _smallWindows = shown;
        }
    }

    private QuickLookSnapshot? _smallWindows;

    private QuickLookSnapshot? PeekRows(OverviewQuery startup, DateTimeOffset now)
    {
        var fence = tracker.Capture();
        var look = _cache.TryGetValue(startup.Key, out var entry) ? InScope(entry, fence, now)?.Data.QuickLook : null;
        if (_windowsWithdrawn is { } withdrawn && SameOwner(withdrawn.BootId, withdrawn.ScopeEpoch, fence) && look is not null)
        {
            if (RevivesWithdrawn(look.Rows, withdrawn.Floor))
                look = look with { Rows = look.Rows.Where(r => r.Provider != "openai").ToArray() };
        }
        if (_recentWindows is { } recent && SameOwner(recent.Fence.BootId, recent.Fence.ScopeEpoch, fence) && recent.Look.AsOf <= now &&
            (look is null || recent.Look.AsOf > look.AsOf))
        {
            if (look is null) return recent.Look.At(now);
            if (!Rewinds(look.Rows, recent.Look.Rows) &&
                !look.Rows.Any(r => r.Provider == "openai" && r.State != "missing" && r.ObservedAt > recent.Look.AsOf) &&
                !look.Rows.Where(r => r.Provider == "openai").SequenceEqual(recent.Look.Rows))
                look = look with { Rows = [.. recent.Look.Rows, .. look.Rows.Where(r => r.Provider != "openai")] };
        }
        return look?.At(now);
    }

    public void Prewarm(OverviewQuery startup, bool displayChanged = false)
    {
        lock (_gate)
        {
            if (displayChanged)
                foreach (var entry in _cache.Values)
                    entry.RefreshDisplay = entry.Query.Route is "bootstrap" or "snapshot";
            Get(startup, viewer: false);
            foreach (var entry in _cache.Values.ToArray())
            {
                if (entry.Query.Key == startup.Key) continue;
                var ttl = entry.Query.Route is "quota-history" or "token-flow"
                    ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(2);
                if (Now - entry.Accessed > ttl)
                {
                    if (!entry.Running) _cache.Remove(entry.Query.Key);
                    continue;
                }
                if (entry.Query.Route != "bootstrap") continue;
                var lastRequest = entry.Accessed;
                Get(entry.Query, viewer: false);
                entry.Accessed = lastRequest;
            }
        }
    }

    // Nobody asks how this ends: the usual pass of a source that fails here reads the same a little later.
    private async Task ReadSourcesAsync() => await Task.WhenAll(sources!.Select(source => source.ReadNowAsync(stopping)));

    // Whether the sources have been read. The first packet after they were asked takes what is there by then.
    // Later ones do not wait for a slow source while others go on: they come at the pace of a page that asks.
    private async Task<bool> SourcesReadAsync(Task read, long askedAt, SnapshotFence? seen, Entry entry)
    {
        if (seen is not { } last)
        {
            bool news;
            lock (_gate) news = entry.Value?.Fence != tracker.Capture();
            await Task.WhenAny(read, Task.Delay(news ? NewsWait : FirstWait, stopping));
            return read.IsCompleted;
        }
        var pause = Stopwatch.GetTimestamp();
        while (!read.IsCompleted && Stopwatch.GetElapsedTime(askedAt) < LastWait && !stopping.IsCancellationRequested)
        {
            if (tracker.Capture() != last && Stopwatch.GetElapsedTime(pause) >= pacing!.Pause(entry.Took, viewed: true, asked: true)) return false;
            await Task.WhenAny(read, Task.Delay(100, stopping));
        }
        return true;
    }

    private async Task RebuildAsync(Entry entry)
    {
        // First-screen indexed queries must not wait behind a full-file sequential read-ahead.
        _ = startup;
        Task? sourcesRead = null;
        long askedAt = 0;
        SnapshotFence? seen = null;
        while (!stopping.IsCancellationRequested)
        {
            bool catchUp;
            lock (_gate) (catchUp, entry.CatchUp) = (entry.CatchUp, false);
            if (catchUp) (sourcesRead, askedAt, seen) = (ReadSourcesAsync(), Stopwatch.GetTimestamp(), null);
            if (sourcesRead is not null && await SourcesReadAsync(sourcesRead, askedAt, seen, entry)) sourcesRead = null;
            var captured = tracker.Capture();
            seen = captured;
            var at = Now;
            lock (_gate)
            {
                // The sources had nothing new after all. What is shown is current, and saying so reads nothing.
                if (entry is { MustRead: false, RefreshDisplay: false, HasPublishedData: true, Value: { } shown }
                    && shown.Fence == captured && at < shown.AsOf.AddMinutes(1) && !(shown.ValidUntil <= at.AddSeconds(3)))
                {
                    if (sourcesRead is not null || entry.CatchUp) continue;
                    if (tracker.TryPublish(entry.Query.Key, captured, (seq, _) =>
                            entry.Value = shown with { SnapshotSeq = seq, RefreshPending = false, RefreshState = "ready" }))
                    {
                        entry.SignalPublished();
                        entry.Running = false;
                        return;
                    }
                }
                entry.MustRead = entry.RefreshDisplay = false;
            }
            OverviewRead data;
            try { data = await read(entry.Query, at, stopping); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception)
            {
                lock (_gate)
                {
                    var previous = entry.Value!;
                    var withdrawn = previous.PendingWithdrawal(accountHeld);
                    if (withdrawn != SnapshotSource.None) previous = previous.WithoutAccountsOf(withdrawn, accountHeld, Now);
                    else if (previous.ValidUntil <= Now) previous = previous.WithdrawExpired(Now);
                    tracker.TryPublish(entry.Query.Key, previous.Fence, (seq, pending) =>
                        entry.Value = previous with { SnapshotSeq = seq, RefreshState = "failed", RefreshPending = pending });
                    entry.RetryAt = Now.AddSeconds(5);
                    entry.Running = false;
                    entry.SignalPublished();
                }
                return;
            }

            lock (_gate)
            {
                if (stopping.IsCancellationRequested) return;
                var next = new OverviewSnapshot(captured, 0, at, data, "ready", false);
                if (next.ValidUntil <= Now) next = next.WithdrawExpired(Now);
                bool accepted = tracker.TryPublish(entry.Query.Key, captured, (seq, pending) =>
                {
                    (entry.HasPublishedData, entry.Blank) = (true, false);
                    bool stillPending = pacing is not null ? entry.RefreshDisplay || entry.CatchUp || sourcesRead is not null : pending;
                    entry.Value = next with { SnapshotSeq = seq, RefreshPending = stillPending,
                        RefreshState = stillPending ? "refreshing" : "ready" };
                });
                if (accepted && data.Quota is { } figures) Quota.Take(captured, figures, at, Now);
                entry.Took = Now - at is var took && took > TimeSpan.Zero ? took : TimeSpan.Zero;
                entry.SignalPublished();
                // Single owner retains the slot for exactly one follow-up, even
                // when many commits or readers arrived during this scan.
                if (pacing is not null && !InStartupGrace(Now))
                {
                    if (accepted && !entry.RefreshDisplay && !entry.CatchUp && sourcesRead is null)
                    {
                        entry.Running = false;
                        return;
                    }
                }
                else if (accepted && !entry.RefreshDisplay && !entry.Value!.RefreshPending && tracker.Capture() == captured)
                {
                    entry.Running = false;
                    return;
                }
            }
        }
    }
}
