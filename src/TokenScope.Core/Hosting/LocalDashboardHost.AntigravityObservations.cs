using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using TokenScope.Core.Analytics;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private AntigravityObservationPublisher? _agPublisher;
    private AntigravityObservationStore? _agStore;
    private CancellationTokenSource? _agLifetime;
    private Task? _agWorker;
    private OverviewQuotaReader? _agOverviewReader;

    private void StartAntigravityObservations(string dashboardDataDirectory, ISnapshotRevisionTracker tracker)
    {
        var store = new AntigravityObservationStore(
            Path.Combine(dashboardDataDirectory, "antigravity-observations"), tracker);
        _agStore = store;
        var lifetime = new CancellationTokenSource();
        _agLifetime = lifetime;
        Volatile.Write(ref _agPublisher, new(store, tracker, lifetime.Token));
        _agOverviewReader = (at, days, token) => ReadAntigravityOverviewAsync(store, tracker, at, days, token);
        OverviewGoogleQuota ??= _agOverviewReader;
        var worker = new AntigravityObservationWorker(_t3CodeAnalytics, store);
        _agWorker = Task.Run(() => worker.RunAsync(lifetime.Token));
    }

    private async Task StopAntigravityObservationsAsync()
    {
        if (Interlocked.Exchange(ref _agLifetime, null) is not { } lifetime) return;
        using (lifetime)
        {
            var publisher = Interlocked.Exchange(ref _agPublisher, null);
            if (ReferenceEquals(OverviewGoogleQuota, _agOverviewReader)) OverviewGoogleQuota = null;
            _agOverviewReader = null;
            await lifetime.CancelAsync();
            if (_agWorker is { } worker) await worker;
            publisher?.Dispose();
        }
    }

    internal static Task<OverviewQuota> ReadAntigravityOverviewAsync(AntigravityObservationStore store,
        ISnapshotRevisionTracker tracker, DateTimeOffset at, int days, CancellationToken token)
    {
        using var snapshot = store.OpenSnapshot(tracker);
        var view = snapshot.Project(at, at.AddDays(-days), at, null, token, out _);
        var balances = new List<OverviewBalance>();
        var lines = new List<OverviewLine>();
        DateTimeOffset? recordedThrough = null;
        foreach (var instance in view.Instances)
        {
            foreach (var pool in instance.Pools)
            {
                var current = pool.Current;
                var reasons = pool.Reasons.Concat(instance.Reasons).Distinct().ToArray();
                balances.Add(new("google", instance.InstanceKey, null, pool.PoolKey, null,
                    current?.CheckedAt, current?.ResetAt, current?.UsedPercent, current?.RemainingPercent,
                    null, null, [], current?.State ?? "unavailable", current is null ? "gap" : "native",
                    current is null ? null : AntigravityObservationStore.Expires(current), reasons)
                {
                    Owner = instance.Owner, Pool = new(GroupName: pool.GroupName, PoolName: pool.PoolName, WindowSeconds: pool.WindowSeconds),
                    Last = pool.Last is { } known ? new(known.CheckedAt, known.UsedPercent, known.ResetAt, null) : null
                });

                var cuts = pool.Transitions.Where(edge => edge.Kind == "gap").Select(edge => edge.To).ToHashSet();
                var points = pool.History.Select(point => new OverviewPoint(point.CheckedAt, point.UsedPercent, point.ResetAt,
                    point.State is "missing" or "conflict" ? point.State : cuts.Contains(point.CheckedAt) ? "gap" : null))
                    .ToArray();
                lines.Add(new("google", instance.InstanceKey, pool.PoolKey, points, reasons)
                {
                    Pool = new(GroupName: pool.GroupName, PoolName: pool.PoolName, WindowSeconds: pool.WindowSeconds)
                });

                DateTimeOffset? last = current?.CheckedAt ?? points.LastOrDefault()?.At;
                if (recordedThrough is null || last > recordedThrough) recordedThrough = last;
            }
        }

        if (balances.Count == 0) balances.Add(new("google", null, null, null, null,
            null, null, null, null, null, null, [], "unavailable", "gap", null, view.Reasons));
        return Task.FromResult(new OverviewQuota(balances.ToArray(), lines.ToArray(), recordedThrough));
    }

    private void MapAntigravityObservationEndpoints(WebApplication app) =>
        AntigravityObservationPublisher.Map(app, () => Volatile.Read(ref _agPublisher));
}

internal sealed class AntigravityObservationPublisher(
    AntigravityObservationStore store, ISnapshotRevisionTracker tracker, CancellationToken lifetime = default)
    : IDisposable
{
    internal const string Route = "/api/v1/t3/antigravity/observations";
    private const long MaxSafeInteger = 9_007_199_254_740_991;
    private static readonly Regex Timestamp = new(
        @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly object _gate = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly Dictionary<(Request, long), Task<Publication?>> _inflight = [];
    private bool _disposed;

    private sealed record Request(DateTimeOffset? From, DateTimeOffset? To, string? Instance);
    private sealed record Publication(SnapshotFence Fence, long Version, AgView View, DateTimeOffset AsOf,
        long Seq, bool Pending, bool Failed);

    internal static void Map(WebApplication app, Func<AntigravityObservationPublisher?> getPublisher) =>
        app.MapGet(Route, async Task<IResult> (HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!Parse(context.Request.Query, DateTimeOffset.UtcNow, out var request))
                return InvalidQuery();
            var publisher = getPublisher();
            if (publisher is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            try
            {
                return await publisher.GetAsync(request, token);
            }
            catch (OverflowException)
            {
                return Results.Json(new { error = "overflow" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

    private static IResult InvalidQuery() => Results.BadRequest(new { error = "invalid_query" });

    private static bool Parse(IQueryCollection query, DateTimeOffset now, out Request request)
    {
        request = new(null, null, null);
        foreach (var (name, values) in query)
        {
            if (values.Count != 1 || values[0] is not { Length: > 0 } text) return false;
            if (name == "instanceKey")
            {
                if (text.Length != 64 || text.Any(c => !char.IsAsciiHexDigitLower(c))) return false;
                request = request with { Instance = text };
                continue;
            }
            if (name is not ("from" or "to") || !Timestamp.IsMatch(text)
                || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
                return false;
            request = name == "from" ? request with { From = instant.ToUniversalTime() }
                : request with { To = instant.ToUniversalTime() };
        }

        var to = request.To ?? now;
        if (to > now || (request.From is null && to < DateTimeOffset.MinValue.AddDays(1))) return false;
        var from = request.From ?? to.AddDays(-1);
        return from < to && to - from <= TimeSpan.FromDays(30);
    }

    private async Task<IResult> GetAsync(Request request, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lifetime.ThrowIfCancellationRequested();
            Task<Publication?> build;
            long epoch;
            lock (_gate)
            {
                var state = store.State;
                var now = DateTimeOffset.UtcNow;
                var captured = tracker.Capture();
                epoch = captured.ScopeEpoch;
                if (_cache.TryGetValue(request, out Publication? prior) && prior is not null
                    && prior.Fence == captured && prior.Version == state.Version
                    && (!prior.Failed || prior.AsOf.AddMinutes(1) > now)
                    && (prior.View.ValidUntil is null || prior.View.ValidUntil > now))
                    return Json(prior);
                build = StartBuild(request, epoch);
            }

            var published = await build.WaitAsync(token);
            var current = tracker.Capture();
            if (current.ScopeEpoch != epoch
                || published?.View.ValidUntil is { } expiry && expiry <= DateTimeOffset.UtcNow) continue;
            return published is null ? InvalidQuery() : Json(published);
        }
    }

    private Task<Publication?> StartBuild(Request request, long epoch)
    {
        var key = (request, epoch);
        if (_inflight.TryGetValue(key, out var existing)) return existing;

        var build = Task.Run(() =>
        {
            Publication? result = null;
            try
            {
                result = Build(request, epoch);
                return result;
            }
            finally
            {
                lock (_gate)
                {
                    _inflight.Remove(key);
                    if (!_disposed && result is { Pending: true, Failed: false }
                        && store.State.Polled && tracker.Capture().ScopeEpoch == epoch
                        && (tracker.Capture() != result.Fence || store.State.Version != result.Version))
                        _ = StartBuild(request, epoch);
                }
            }
        });
        _inflight.Add(key, build);
        return build;
    }

    private Publication? Build(Request request, long epoch)
    {
        lifetime.ThrowIfCancellationRequested();
        using var snapshot = store.OpenSnapshot(tracker);
        if (snapshot.Fence.ScopeEpoch != epoch) return null;

        var asOf = DateTimeOffset.UtcNow;
        var to = request.To ?? asOf;
        var from = request.From ?? to.AddDays(-1);
        var view = snapshot.Project(asOf, from, to, request.Instance, lifetime, out var knownInstance);
        if (!knownInstance) return null;
        var failed = view.Reasons.Any(reason => reason is "write_failed" or "read_failed"
            or "cache_invalid" or "cache_unreadable" or "settings_invalid" or "settings_unreadable");
        var fence = snapshot.Fence;
        var revisions = fence.InputRevisions;
        if (new[] { fence.ScopeEpoch, revisions.Codex, revisions.Claude, revisions.T3, revisions.Ag, revisions.Backfill }
                .Any(value => value is < 0 or > MaxSafeInteger))
            throw new OverflowException();

        Publication? publication = null;
        var key = string.Concat(Route, "|", request.Instance, "|", request.From?.ToString("O"),
            "|", request.To?.ToString("O"));
        lock (_gate)
        {
            if (_disposed) return null;
            if (view.Reasons.Contains("read_failed")
                && _cache.TryGetValue(request, out Publication? previous) && previous?.Fence.ScopeEpoch == epoch)
                view = RetainHistory(view, previous.View, from, to);
            var changed = store.State.Version != snapshot.Version;
            tracker.TryPublish(key, fence, (seq, pending) =>
            {
                if (seq is < 0 or > MaxSafeInteger) throw new OverflowException();
                publication = new(fence, snapshot.Version, view, asOf, seq, pending || changed || !snapshot.Polled, failed);
                _cache.Set(request, publication, new MemoryCacheEntryOptions { Size = 1 });
            });
        }
        return publication;
    }

    private static AgView RetainHistory(AgView view, AgView previous, DateTimeOffset from, DateTimeOffset to) =>
        view with
        {
            Instances = view.Instances.Select(instance =>
            {
                if (!instance.Reasons.Contains("read_failed")) return instance;
                var history = previous.Instances.FirstOrDefault(i => i.InstanceKey == instance.InstanceKey);
                if (history is null) return instance;
                return instance with
                {
                    Pools = history.Pools.Select(pool => pool with
                    {
                        Current = null,
                        History = pool.History.Where(point => point.CheckedAt >= from && point.CheckedAt < to).ToArray(),
                        Transitions = pool.Transitions.Where(edge => edge.To >= from && edge.To < to).ToArray(),
                        Reasons = pool.Reasons.Contains("read_failed", StringComparer.Ordinal)
                            ? pool.Reasons
                            : [.. pool.Reasons, "read_failed"]
                    }).ToArray()
                };
            }).ToArray()
        };

    private static IResult Json(Publication p) => Results.Json(new
    {
        schemaVersion = 1,
        bootId = p.Fence.BootId,
        scopeEpoch = p.Fence.ScopeEpoch,
        snapshotSeq = p.Seq,
        inputRevisions = p.Fence.InputRevisions,
        asOf = p.AsOf,
        validUntil = p.View.ValidUntil,
        coverage = p.View.Coverage,
        refreshState = p.Failed ? "failed" : p.Pending ? "refreshing" : "ready",
        refreshPending = p.Pending,
        reasons = p.View.Reasons,
        instances = p.View.Instances
    });

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _cache.Dispose();
        }
    }
}

